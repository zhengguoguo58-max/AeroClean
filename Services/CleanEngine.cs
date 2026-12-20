using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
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

    public sealed class DriverPackageMatch
    {
        public string Path { get; set; } = string.Empty;
        public string MatchEvidence { get; set; } = string.Empty;
    }

    public sealed class CommandExecutionResult
    {
        public int ExitCode { get; set; }
        public string? LastOutputLine { get; set; }
        public string? LastErrorLine { get; set; }
        public bool Succeeded => ExitCode == 0;

        public string DiagnosticSummary =>
            !string.IsNullOrWhiteSpace(LastErrorLine)
                ? LastErrorLine!
                : (!string.IsNullOrWhiteSpace(LastOutputLine) ? LastOutputLine! : string.Empty);
    }

    public sealed class CleanOperationResult
    {
        public long AttemptedBytes { get; set; }
        public long FreedBytes { get; set; }
        public int SkippedFileCount { get; set; }
        public int SkippedDirAccessCount { get; set; }
        public int SkippedDirDeleteCount { get; set; }
        public string? WarningMessage { get; set; }

        public int TotalSkippedCount => SkippedFileCount + SkippedDirAccessCount + SkippedDirDeleteCount;
        public bool HasWarning => !string.IsNullOrWhiteSpace(WarningMessage);

        public static CleanOperationResult Empty => new CleanOperationResult();

        public static CleanOperationResult operator +(CleanOperationResult a, CleanOperationResult b) => new CleanOperationResult
        {
            AttemptedBytes = a.AttemptedBytes + b.AttemptedBytes,
            FreedBytes = a.FreedBytes + b.FreedBytes,
            SkippedFileCount = a.SkippedFileCount + b.SkippedFileCount,
            SkippedDirAccessCount = a.SkippedDirAccessCount + b.SkippedDirAccessCount,
            SkippedDirDeleteCount = a.SkippedDirDeleteCount + b.SkippedDirDeleteCount,
            WarningMessage = CombineWarnings(a.WarningMessage, b.WarningMessage)
        };

        private static string? CombineWarnings(string? first, string? second)
        {
            if (string.IsNullOrWhiteSpace(first)) return second;
            if (string.IsNullOrWhiteSpace(second)) return first;
            return first + "；" + second;
        }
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

        private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 =
            new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        private const uint WTD_UI_NONE = 2;
        private const uint WTD_REVOKE_NONE = 0;
        private const uint WTD_CHOICE_FILE = 1;
        private const uint WTD_STATEACTION_VERIFY = 1;
        private const uint WTD_STATEACTION_CLOSE = 2;
        private const uint WTD_REVOCATION_CHECK_NONE = 0x00000010;
        private const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x00001000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            public string pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public string? pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
        }

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(
            IntPtr hwnd,
            [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID,
            ref WINTRUST_DATA pWVTData);

        private static bool VerifyAuthenticodeTrust(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return false;

            IntPtr fileInfoPtr = IntPtr.Zero;
            var trustData = new WINTRUST_DATA();
            bool verifiedCalled = false;

            try
            {
                var fileInfo = new WINTRUST_FILE_INFO
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)),
                    pcwszFilePath = filePath,
                    hFile = IntPtr.Zero,
                    pgKnownSubject = IntPtr.Zero
                };

                fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)));
                Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

                trustData = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA)),
                    dwUIChoice = WTD_UI_NONE,
                    fdwRevocationChecks = WTD_REVOKE_NONE,
                    dwUnionChoice = WTD_CHOICE_FILE,
                    pFile = fileInfoPtr,
                    dwStateAction = WTD_STATEACTION_VERIFY,
                    dwProvFlags = WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL,
                    dwUIContext = 0
                };

                verifiedCalled = true;
                int status = WinVerifyTrust(IntPtr.Zero, WINTRUST_ACTION_GENERIC_VERIFY_V2, ref trustData);
                return status == 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (verifiedCalled)
                {
                    try
                    {
                        trustData.dwStateAction = WTD_STATEACTION_CLOSE;
                        WinVerifyTrust(IntPtr.Zero, WINTRUST_ACTION_GENERIC_VERIFY_V2, ref trustData);
                    }
                    catch { }
                }

                if (fileInfoPtr != IntPtr.Zero)
                {
                    Marshal.DestroyStructure(fileInfoPtr, typeof(WINTRUST_FILE_INFO));
                    Marshal.FreeHGlobal(fileInfoPtr);
                }
            }
        }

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

        public static CleanOperationResult EmptySystemRecycleBin()
        {
            long before = GetSystemRecycleBinSize();
            if (before == 0) return CleanOperationResult.Empty;
            int hr = SHEmptyRecycleBinW(IntPtr.Zero, SystemDriveRoot, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
            // S_OK (0) or E_UNEXPECTED (0x8000FFFF when already empty)
            if (hr != 0 && hr != unchecked((int)0x8000FFFF))
            {
                throw new InvalidOperationException($"清空回收站失败（HRESULT 0x{hr:X8}）。");
            }
            long after = GetSystemRecycleBinSize();
            return new CleanOperationResult
            {
                AttemptedBytes = before,
                FreedBytes = Math.Max(0, before - after)
            };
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

        public static CleanOperationResult ClearDirectoryContents(string rootPath, CancellationToken ct, TimeSpan? minFileAge = null)
        {
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
                return CleanOperationResult.Empty;

            DateTime? cutoffUtc = minFileAge.HasValue ? DateTime.UtcNow - minFileAge.Value : (DateTime?)null;
            long attempted = 0;
            long deleted = 0;
            int skippedFiles = 0;
            int skippedDirAccess = 0;
            int skippedDirDelete = 0;
            DeleteChildrenSafe(rootPath, ct, cutoffUtc, ref attempted, ref deleted, ref skippedFiles, ref skippedDirAccess, ref skippedDirDelete);
            return new CleanOperationResult
            {
                AttemptedBytes = attempted,
                FreedBytes = deleted,
                SkippedFileCount = skippedFiles,
                SkippedDirAccessCount = skippedDirAccess,
                SkippedDirDeleteCount = skippedDirDelete
            };
        }

        private static void DeleteChildrenSafe(
            string rootPath,
            CancellationToken ct,
            DateTime? cutoffUtc,
            ref long attemptedBytes,
            ref long deletedBytes,
            ref int skippedFileCount,
            ref int skippedDirAccessCount,
            ref int skippedDirDeleteCount)
        {
            DirectoryInfo root;
            try
            {
                root = new DirectoryInfo(rootPath);
                if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return;
            }
            catch
            {
                skippedDirAccessCount++;
                return;
            }

            try
            {
                foreach (var file in root.EnumerateFiles())
                {
                    ct.ThrowIfCancellationRequested();
                    long fileLen = 0;
                    try
                    {
                        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            continue;
                        if (cutoffUtc.HasValue && (file.CreationTimeUtc > cutoffUtc.Value || file.LastWriteTimeUtc > cutoffUtc.Value))
                            continue;
                        fileLen = file.Length;
                        attemptedBytes += fileLen;
                        if (file.IsReadOnly)
                            file.IsReadOnly = false;
                        file.Delete();
                        deletedBytes += fileLen;
                    }
                    catch
                    {
                        skippedFileCount++;
                    }
                }
            }
            catch
            {
                skippedDirAccessCount++;
            }

            try
            {
                foreach (var dir in root.EnumerateDirectories())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            continue;
                        // Protect recently created directories (and any old-timestamped files extracted/copied into them)
                        if (cutoffUtc.HasValue && dir.CreationTimeUtc > cutoffUtc.Value)
                            continue;
                    }
                    catch
                    {
                        skippedDirAccessCount++;
                        continue;
                    }

                    DeleteChildrenSafe(
                        dir.FullName,
                        ct,
                        cutoffUtc,
                        ref attemptedBytes,
                        ref deletedBytes,
                        ref skippedFileCount,
                        ref skippedDirAccessCount,
                        ref skippedDirDeleteCount);

                    bool isEmpty;
                    try
                    {
                        isEmpty = !Directory.EnumerateFileSystemEntries(dir.FullName).Any();
                    }
                    catch
                    {
                        skippedDirAccessCount++;
                        continue;
                    }

                    if (isEmpty)
                    {
                        try
                        {
                            dir.Attributes = FileAttributes.Normal;
                            dir.Delete(false);
                        }
                        catch
                        {
                            skippedDirDeleteCount++;
                        }
                    }
                }
            }
            catch
            {
                skippedDirAccessCount++;
            }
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

        public static CleanOperationResult ClearPatternFiles(string dirPath, string searchPattern, CancellationToken ct)
        {
            if (!Directory.Exists(dirPath)) return CleanOperationResult.Empty;
            long attempted = 0;
            long deleted = 0;
            int skippedFiles = 0;
            int skippedDirAccess = 0;
            try
            {
                foreach (var file in new DirectoryInfo(dirPath).EnumerateFiles(searchPattern))
                {
                    ct.ThrowIfCancellationRequested();
                    long fileLen = 0;
                    try
                    {
                        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                        fileLen = file.Length;
                        attempted += fileLen;
                        if (file.IsReadOnly) file.IsReadOnly = false;
                        file.Delete();
                        deleted += fileLen;
                    }
                    catch
                    {
                        skippedFiles++;
                    }
                }
            }
            catch
            {
                skippedDirAccess++;
            }
            return new CleanOperationResult
            {
                AttemptedBytes = attempted,
                FreedBytes = deleted,
                SkippedFileCount = skippedFiles,
                SkippedDirAccessCount = skippedDirAccess
            };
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

        public static List<BrowserTarget> RequestGracefulBrowserClose(IEnumerable<BrowserTarget> browsers, int timeoutMs = 5000)
        {
            var targets = browsers.ToList();
            foreach (var b in targets)
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(b.ProcessName))
                    {
                        try
                        {
                            if (p.MainWindowHandle != IntPtr.Zero)
                                p.CloseMainWindow();
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                catch { }
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                var remaining = GetRunningBrowsers(targets);
                if (remaining.Count == 0)
                    return remaining;
                Thread.Sleep(250);
            }

            return GetRunningBrowsers(targets);
        }

        public static void ForceCloseBrowserProcesses(IEnumerable<BrowserTarget> browsers)
        {
            var targets = browsers.ToList();
            foreach (var b in targets)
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

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1500)
            {
                if (GetRunningBrowsers(targets).Count == 0)
                    break;
                Thread.Sleep(150);
            }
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
                    try
                    {
                        string candidate = Path.Combine(trimmed, command + ext);
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch { }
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

        private static void KillProcessTree(Process proc)
        {
            try
            {
                if (proc.HasExited) return;
                int pid = proc.Id;
                try
                {
                    using (var killer = Process.Start(new ProcessStartInfo
                    {
                        FileName = "taskkill.exe",
                        Arguments = $"/F /T /PID {pid}",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    }))
                    {
                        killer?.WaitForExit(3000);
                    }
                }
                catch { }

                try
                {
                    if (!proc.HasExited) proc.Kill();
                }
                catch { }
            }
            catch { }
        }

        private static Task WaitForProcessExitAsync(Process proc, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, __) => tcs.TrySetResult(true);

            if (proc.HasExited)
            {
                tcs.TrySetResult(true);
                return tcs.Task;
            }

            var reg = ct.Register(() =>
            {
                KillProcessTree(proc);
                tcs.TrySetCanceled();
            });

            return tcs.Task.ContinueWith(t =>
            {
                reg.Dispose();
                if (t.IsCanceled) throw new OperationCanceledException(ct);
            }, TaskScheduler.Default);
        }

        public static async Task<CommandExecutionResult> RunHiddenCommandWithResultAsync(
            string fileName,
            string arguments,
            Action<string>? onOutput,
            CancellationToken ct,
            int timeoutSeconds = 180)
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

            string? lastOutput = null;
            string? lastError = null;
            var outputLock = new object();

            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                if (timeoutSeconds > 0)
                    linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

                using (var proc = new Process { StartInfo = psi })
                {
                    proc.OutputDataReceived += (_, e) =>
                    {
                        if (!string.IsNullOrWhiteSpace(e.Data))
                        {
                            string trimmed = e.Data.Trim();
                            lock (outputLock) { lastOutput = trimmed; }
                            try { onOutput?.Invoke(trimmed); } catch { }
                        }
                    };
                    proc.ErrorDataReceived += (_, e) =>
                    {
                        if (!string.IsNullOrWhiteSpace(e.Data))
                        {
                            string trimmed = e.Data.Trim();
                            lock (outputLock) { lastError = trimmed; }
                            try { onOutput?.Invoke(trimmed); } catch { }
                        }
                    };

                    proc.Start();
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    try
                    {
                        await WaitForProcessExitAsync(proc, linkedCts.Token).ConfigureAwait(false);
                        // Bound wait so orphaned child processes holding stdout/stderr handles never hang forever
                        proc.WaitForExit(3000);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && linkedCts.IsCancellationRequested)
                    {
                        try { proc.CancelOutputRead(); } catch { }
                        try { proc.CancelErrorRead(); } catch { }
                        KillProcessTree(proc);
                        throw new TimeoutException($"命令 {Path.GetFileName(fileName)} 执行超时（超过 {timeoutSeconds} 秒），已自动中止。");
                    }
                    catch (OperationCanceledException)
                    {
                        try { proc.CancelOutputRead(); } catch { }
                        try { proc.CancelErrorRead(); } catch { }
                        KillProcessTree(proc);
                        throw;
                    }

                    int exitCode = -1;
                    try { exitCode = proc.HasExited ? proc.ExitCode : -1; } catch { }

                    lock (outputLock)
                    {
                        return new CommandExecutionResult
                        {
                            ExitCode = exitCode,
                            LastOutputLine = lastOutput,
                            LastErrorLine = lastError
                        };
                    }
                }
            }
        }

        public static void EnsureCommandSucceeded(CommandExecutionResult result, string commandLabel, params int[] allowedExitCodes)
        {
            if (result.ExitCode == 0 || (allowedExitCodes != null && allowedExitCodes.Contains(result.ExitCode)))
                return;

            string detail = result.DiagnosticSummary;
            string suffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : $"：{detail}";
            throw new InvalidOperationException($"{commandLabel} 执行失败（退出码 {result.ExitCode}）{suffix}");
        }

        public static async Task<bool> IsServiceRunningAsync(string serviceName, CancellationToken ct)
        {
            bool running = false;
            await RunHiddenCommandWithResultAsync("sc.exe", $"query {serviceName}", line =>
            {
                if (line.IndexOf("RUNNING", StringComparison.OrdinalIgnoreCase) >= 0)
                    running = true;
            }, ct);
            return running;
        }

        public static async Task<CleanOperationResult> CleanWindowsUpdateCacheAsync(Action<string> log, CancellationToken ct)
        {
            string wuPath = Path.Combine(WindowsDir, "SoftwareDistribution", "Download");
            if (!Directory.Exists(wuPath)) return CleanOperationResult.Empty;

            var servicesToRestore = new List<string>();
            try
            {
                foreach (var svc in new[] { "wuauserv", "bits" })
                {
                    if (await IsServiceRunningAsync(svc, ct).ConfigureAwait(false))
                    {
                        log($"暂停服务 {svc}...");
                        var stopRes = await RunHiddenCommandWithResultAsync("sc.exe", $"stop {svc}", null, ct, timeoutSeconds: 30).ConfigureAwait(false);
                        // 0 = success, 1062 = already stopped
                        if (stopRes.ExitCode == 0)
                        {
                            servicesToRestore.Add(svc);
                        }
                        else if (stopRes.ExitCode != 1062)
                        {
                            log($"[警告] 暂停服务 {svc} 返回退出码 {stopRes.ExitCode}，部分更新文件可能被占用。");
                        }
                    }
                }

                if (servicesToRestore.Count > 0)
                    await Task.Delay(1200, ct).ConfigureAwait(false);

                return await Task.Run(() => ClearDirectoryContents(wuPath, ct), ct).ConfigureAwait(false);
            }
            finally
            {
                foreach (var svc in servicesToRestore)
                {
                    log($"恢复服务 {svc}...");
                    try
                    {
                        var startRes = await RunHiddenCommandWithResultAsync("sc.exe", $"start {svc}", null, CancellationToken.None, timeoutSeconds: 30).ConfigureAwait(false);
                        if (startRes.ExitCode != 0 && startRes.ExitCode != 1056)
                            log($"[警告] 恢复服务 {svc} 返回退出码 {startRes.ExitCode}。");
                    }
                    catch (Exception ex)
                    {
                        log($"[警告] 恢复服务 {svc} 异常：{ex.Message}");
                    }
                }
            }
        }

        public static async Task<CleanOperationResult> CleanDeliveryOptimizationAsync(Action<string> log, CancellationToken ct)
        {
            string doCachePath = Path.Combine(WindowsDir, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache");
            long estimated = await Task.Run(() => GetDirectorySize(doCachePath, ct), ct).ConfigureAwait(false);
            var (beforeFree, _) = GetSystemDriveSpace();
            var res = await RunHiddenCommandWithResultAsync(
                "powershell.exe",
                "-NoProfile -Command \"Delete-DeliveryOptimizationCache -Force -ErrorAction Stop\"",
                line => log($"[DO] {line}"),
                ct,
                timeoutSeconds: 120).ConfigureAwait(false);
            EnsureCommandSucceeded(res, "传递优化缓存清理");
            var (afterFree, _) = GetSystemDriveSpace();
            return new CleanOperationResult
            {
                AttemptedBytes = estimated,
                FreedBytes = Math.Max(0, afterFree - beforeFree)
            };
        }

        // --- 1. CBS Logs (Windows\Logs\CBS) ---
        public static string CbsLogsPath => Path.Combine(WindowsDir, "Logs", "CBS");

        public static async Task<CleanOperationResult> CleanCbsLogsAsync(Action<string> log, CancellationToken ct)
        {
            if (!Directory.Exists(CbsLogsPath)) return CleanOperationResult.Empty;

            bool tiStoppedByUs = false;
            try
            {
                bool tiWasRunning = await IsServiceRunningAsync("TrustedInstaller", ct).ConfigureAwait(false);
                if (tiWasRunning)
                {
                    log("暂停服务 TrustedInstaller...");
                    var stopRes = await RunHiddenCommandWithResultAsync("sc.exe", "stop TrustedInstaller", null, ct, timeoutSeconds: 30).ConfigureAwait(false);
                    if (stopRes.ExitCode == 0)
                    {
                        tiStoppedByUs = true;
                        await Task.Delay(1000, ct).ConfigureAwait(false);
                    }
                    else if (stopRes.ExitCode != 1062)
                    {
                        log($"[警告] 暂停 TrustedInstaller 返回退出码 {stopRes.ExitCode}，部分 CBS 日志可能被占用。");
                    }
                }

                return await Task.Run(() => ClearDirectoryContents(CbsLogsPath, ct), ct).ConfigureAwait(false);
            }
            finally
            {
                if (tiStoppedByUs)
                {
                    log("恢复服务 TrustedInstaller...");
                    try
                    {
                        var startRes = await RunHiddenCommandWithResultAsync("sc.exe", "start TrustedInstaller", null, CancellationToken.None, timeoutSeconds: 30).ConfigureAwait(false);
                        if (startRes.ExitCode != 0 && startRes.ExitCode != 1056)
                            log($"[警告] 恢复 TrustedInstaller 返回退出码 {startRes.ExitCode}。");
                    }
                    catch (Exception ex)
                    {
                        log($"[警告] 恢复 TrustedInstaller 异常：{ex.Message}");
                    }
                }
            }
        }

        // --- 2. Old Driver Installers (strictly verified signed installer package subdirs + pnputil older duplicate OEM drivers) ---
        public static List<string> GetUnpackedDriverDirs()
            => GetUnpackedDriverPackageMatches().Select(m => m.Path).ToList();

        public static List<DriverPackageMatch> GetUnpackedDriverPackageMatches()
        {
            var matched = new Dictionary<string, DriverPackageMatch>(StringComparer.OrdinalIgnoreCase);

            // NVIDIA: never add C:\NVIDIA or C:\NVIDIA\DisplayDriver root directly;
            // only match verified signed installer package subdirectories (up to 3 levels deep)
            string nvRoot = Path.Combine(SystemDriveRoot, "NVIDIA");
            string nvDisplay = Path.Combine(nvRoot, "DisplayDriver");
            if (Directory.Exists(nvDisplay))
            {
                CollectVerifiedDriverSubdirs(nvDisplay, maxDepth: 3, TryMatchNvidiaInstallerDir, matched);
            }
            else if (Directory.Exists(nvRoot))
            {
                CollectVerifiedDriverSubdirs(nvRoot, maxDepth: 2, TryMatchNvidiaInstallerDir, matched);
            }

            // AMD: never add C:\AMD root directly; only match verified signed AMD installer package subdirs
            string amdRoot = Path.Combine(SystemDriveRoot, "AMD");
            if (Directory.Exists(amdRoot))
            {
                CollectVerifiedDriverSubdirs(amdRoot, maxDepth: 2, TryMatchAmdInstallerDir, matched);
            }

            // Intel: only match verified signed Intel graphics installer package subdirs
            string intelDir = Path.Combine(SystemDriveRoot, "Intel", "ExtremeGraphics");
            if (Directory.Exists(intelDir))
            {
                CollectVerifiedDriverSubdirs(intelDir, maxDepth: 2, TryMatchIntelInstallerDir, matched);
            }

            return matched.Values.ToList();
        }

        private static void CollectVerifiedDriverSubdirs(
            string parentDir,
            int maxDepth,
            Func<string, string?> matcher,
            Dictionary<string, DriverPackageMatch> target)
        {
            if (maxDepth <= 0 || !Directory.Exists(parentDir)) return;
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(parentDir))
                {
                    try
                    {
                        var info = new DirectoryInfo(sub);
                        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            continue;

                        string? evidence = matcher(sub);
                        if (!string.IsNullOrEmpty(evidence))
                        {
                            if (!target.ContainsKey(sub))
                                target[sub] = new DriverPackageMatch { Path = sub, MatchEvidence = evidence! };
                            continue;
                        }

                        if (maxDepth > 1)
                            CollectVerifiedDriverSubdirs(sub, maxDepth - 1, matcher, target);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static bool TryGetSignedVendor(string exePath, string[] expectedKeywords, out string signerName)
        {
            signerName = string.Empty;
            if (!VerifyAuthenticodeTrust(exePath))
                return false;

            try
            {
                using (var cert = X509Certificate.CreateFromSignedFile(exePath))
                {
                    string subject = cert.Subject ?? string.Empty;
                    if (!expectedKeywords.Any(k => subject.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0))
                        return false;

                    var cnMatch = Regex.Match(subject, @"CN=([^,]+)", RegexOptions.IgnoreCase);
                    signerName = cnMatch.Success ? cnMatch.Groups[1].Value.Trim().Trim('"') : subject;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static string? TryMatchNvidiaInstallerDir(string dirPath)
        {
            try
            {
                string setupExe = Path.Combine(dirPath, "setup.exe");
                if (!TryGetSignedVendor(setupExe, new[] { "NVIDIA" }, out string signer))
                    return null;

                var signals = new List<string> { $"setup.exe 签名: {signer}" };
                if (Directory.Exists(Path.Combine(dirPath, "Display.Driver")))
                    signals.Add("Display.Driver");
                if (File.Exists(Path.Combine(dirPath, "setup.cfg")))
                    signals.Add("setup.cfg");
                else if (File.Exists(Path.Combine(dirPath, "ListDevices.txt")))
                    signals.Add("ListDevices.txt");

                return signals.Count >= 2 ? string.Join(" + ", signals) : null;
            }
            catch
            {
                return null;
            }
        }

        private static string? TryMatchAmdInstallerDir(string dirPath)
        {
            try
            {
                string setupExe = Path.Combine(dirPath, "Setup.exe");
                string installMgrExe = Path.Combine(dirPath, "Bin64", "InstallManagerApp.exe");

                string? signer = null;
                string signedFile = string.Empty;
                if (TryGetSignedVendor(setupExe, new[] { "Advanced Micro Devices", "AMD" }, out string s1))
                {
                    signer = s1;
                    signedFile = "Setup.exe";
                }
                else if (TryGetSignedVendor(installMgrExe, new[] { "Advanced Micro Devices", "AMD" }, out string s2))
                {
                    signer = s2;
                    signedFile = @"Bin64\InstallManagerApp.exe";
                }

                if (signer == null) return null;

                var signals = new List<string> { $"{signedFile} 签名: {signer}" };
                if (Directory.Exists(Path.Combine(dirPath, "Packages", "Drivers")))
                    signals.Add(@"Packages\Drivers");
                if (File.Exists(Path.Combine(dirPath, "Config", "InstallManager.cfg")))
                    signals.Add(@"Config\InstallManager.cfg");
                else if (File.Exists(installMgrExe) && signedFile != @"Bin64\InstallManagerApp.exe")
                    signals.Add(@"Bin64\InstallManagerApp.exe");

                return signals.Count >= 2 ? string.Join(" + ", signals) : null;
            }
            catch
            {
                return null;
            }
        }

        private static string? TryMatchIntelInstallerDir(string dirPath)
        {
            try
            {
                string setupExe = Path.Combine(dirPath, "Setup.exe");
                string igxpinExe = Path.Combine(dirPath, "igxpin.exe");

                string? signer = null;
                string signedFile = string.Empty;
                if (TryGetSignedVendor(setupExe, new[] { "Intel" }, out string s1))
                {
                    signer = s1;
                    signedFile = "Setup.exe";
                }
                else if (TryGetSignedVendor(igxpinExe, new[] { "Intel" }, out string s2))
                {
                    signer = s2;
                    signedFile = "igxpin.exe";
                }

                if (signer == null) return null;

                var signals = new List<string> { $"{signedFile} 签名: {signer}" };
                string graphicsDir = Path.Combine(dirPath, "Graphics");
                if (Directory.Exists(graphicsDir) && Directory.EnumerateFiles(graphicsDir, "*.inf").Any())
                    signals.Add(@"Graphics\*.inf");
                else if (Directory.EnumerateFiles(dirPath, "igdlh*.inf").Any() || Directory.EnumerateFiles(dirPath, "iigd*.inf").Any())
                    signals.Add("Intel 显卡 INF");

                return signals.Count >= 2 ? string.Join(" + ", signals) : null;
            }
            catch
            {
                return null;
            }
        }

        public static async Task<CleanOperationResult> CleanOldDriversAsync(Action<string> log, CancellationToken ct)
        {
            var (beforeFree, _) = GetSystemDriveSpace();
            var dirResult = await Task.Run(() =>
            {
                var acc = CleanOperationResult.Empty;
                foreach (var dir in GetUnpackedDriverDirs())
                {
                    ct.ThrowIfCancellationRequested();
                    log($"清理驱动解压残留：{dir}");
                    acc += ClearDirectoryContents(dir, ct);
                }
                return acc;
            }, ct).ConfigureAwait(false);

            // Enumerate third-party OEM drivers and safely remove older duplicate versions (without /force)
            var lines = new List<string>();
            var linesLock = new object();
            var enumRes = await RunHiddenCommandWithResultAsync("pnputil.exe", "/enum-drivers", line =>
            {
                lock (linesLock) { lines.Add(line); }
            }, ct, timeoutSeconds: 120).ConfigureAwait(false);
            EnsureCommandSucceeded(enumRes, "pnputil 枚举驱动");

            var driverEntries = ParsePnpUtilDrivers(lines);
            var duplicateGroups = driverEntries
                .GroupBy(d => d.OriginalName, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1);

            int removedCount = 0;
            int skippedInUseCount = 0;
            foreach (var grp in duplicateGroups)
            {
                var ordered = grp.OrderByDescending(d => d.Date).ThenByDescending(d => d.Version).ToList();
                // Keep the newest (index 0), try removing older duplicates without /force
                for (int i = 1; i < ordered.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string oem = ordered[i].PublishedName;
                    log($"尝试移除旧版驱动包：{oem} ({ordered[i].OriginalName})");
                    var delRes = await RunHiddenCommandWithResultAsync("pnputil.exe", $"/delete-driver {oem}", null, ct, timeoutSeconds: 60).ConfigureAwait(false);
                    if (delRes.Succeeded)
                    {
                        removedCount++;
                    }
                    else
                    {
                        skippedInUseCount++;
                        log($"   跳过 {oem}（可能仍在使用或受系统保护，退出码 {delRes.ExitCode}）");
                    }
                }
            }

            if (removedCount > 0 || skippedInUseCount > 0)
                log($"旧版驱动包处理完成：已安全移除 {removedCount} 个，跳过 {skippedInUseCount} 个。");

            var (afterFree, _) = GetSystemDriveSpace();
            return new CleanOperationResult
            {
                AttemptedBytes = dirResult.AttemptedBytes,
                FreedBytes = Math.Max(dirResult.FreedBytes, Math.Max(0, afterFree - beforeFree)),
                SkippedFileCount = dirResult.SkippedFileCount + skippedInUseCount,
                SkippedDirAccessCount = dirResult.SkippedDirAccessCount,
                SkippedDirDeleteCount = dirResult.SkippedDirDeleteCount
            };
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
                        string trimmedCustom = custom!.TrimEnd('\\', '/');
                        string leafName = Path.GetFileName(trimmedCustom);
                        if (leafName.Equals("WeChat Files", StringComparison.OrdinalIgnoreCase) ||
                            leafName.Equals("xwechat_files", StringComparison.OrdinalIgnoreCase))
                        {
                            wechatRoots.Add(trimmedCustom);
                        }
                        else
                        {
                            wechatRoots.Add(Path.Combine(trimmedCustom, "WeChat Files"));
                            wechatRoots.Add(Path.Combine(trimmedCustom, "xwechat_files"));
                        }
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

            // WeChat Roaming webview/plugin pure cache subdirectories only (never delete plugin/runtime roots)
            var explicitCacheSubNames = new[] { "Cache", "Code Cache", "GPUCache", "Temp", "ShaderCache", "GrShaderCache", "DawnCache" };
            foreach (var wcRoamingRoot in new[]
            {
                Path.Combine(RoamingAppData, "Tencent", "WeChat", "XPlugin", "Plugins", "RadiumWMPF"),
                Path.Combine(RoamingAppData, "Tencent", "xwechat", "radium", "web")
            })
            {
                if (!IsOnSystemDrive(wcRoamingRoot)) continue;

                // Direct cache subdirs under the root
                foreach (var subName in explicitCacheSubNames)
                {
                    string directCache = Path.Combine(wcRoamingRoot, subName);
                    if (IsOnSystemDrive(directCache))
                    {
                        paths.Add(directCache);
                        appNames.Add("微信");
                    }
                }

                // 1-level version/profile subdirs containing explicit cache folders
                try
                {
                    foreach (var childDir in Directory.EnumerateDirectories(wcRoamingRoot))
                    {
                        foreach (var subName in explicitCacheSubNames)
                        {
                            string nestedCache = Path.Combine(childDir, subName);
                            if (IsOnSystemDrive(nestedCache))
                            {
                                paths.Add(nestedCache);
                                appNames.Add("微信");
                            }
                        }
                    }
                }
                catch { }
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

        public static async Task<CleanOperationResult> CleanWindowsOldAsync(Action<string> log, CancellationToken ct)
        {
            if (!HasWindowsOld()) return CleanOperationResult.Empty;
            long estimated = await Task.Run(() => GetDirectorySize(WindowsOldPath, ct), ct).ConfigureAwait(false);
            var (beforeFree, _) = GetSystemDriveSpace();
            const string regPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\Previous Installations";
            const string flagName = "StateFlags0099";

            bool hadPreviousValue = false;
            object? previousValue = null;
            RegistryValueKind previousKind = RegistryValueKind.DWord;
            bool flagWritten = false;
            string? restoreWarning = null;

            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(regPath, true))
                {
                    if (key == null)
                    {
                        throw new InvalidOperationException("未找到系统磁盘清理 Previous Installations 注册项。");
                    }

                    previousValue = key.GetValue(flagName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (previousValue != null)
                    {
                        hadPreviousValue = true;
                        previousKind = key.GetValueKind(flagName);
                    }

                    key.SetValue(flagName, 2, RegistryValueKind.DWord);
                    flagWritten = true;
                }

                log("正在调用 Windows 磁盘清理引擎安全移除 Windows.old，请耐心等待...");
                var res = await RunHiddenCommandWithResultAsync("cleanmgr.exe", "/sagerun:99", null, ct, timeoutSeconds: 900).ConfigureAwait(false);
                EnsureCommandSucceeded(res, "Windows.old 磁盘清理 (cleanmgr)");
            }
            finally
            {
                if (flagWritten)
                {
                    try
                    {
                        using (var key = Registry.LocalMachine.OpenSubKey(regPath, true))
                        {
                            if (key != null)
                            {
                                if (hadPreviousValue && previousValue != null)
                                    key.SetValue(flagName, previousValue, previousKind);
                                else
                                    key.DeleteValue(flagName, false);
                            }
                            else
                            {
                                restoreWarning = $"清理后未能重新打开注册表项以恢复 {flagName}";
                                log($"[警告] {restoreWarning}。");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        restoreWarning = $"清理完成但恢复注册表项 {flagName} 原状态失败：{ex.Message}";
                        log($"[警告] {restoreWarning}");
                    }
                }
            }

            var (afterFree, _) = GetSystemDriveSpace();
            return new CleanOperationResult
            {
                AttemptedBytes = estimated,
                FreedBytes = Math.Max(0, afterFree - beforeFree),
                WarningMessage = restoreWarning
            };
        }

        // --- 5. Old Restore Points (keep newest 1, delete older shadow copies) ---
        public static async Task<CleanOperationResult> CleanOldRestorePointsAsync(Action<string> log, CancellationToken ct)
        {
            var (beforeFree, _) = GetSystemDriveSpace();
            var ids = new List<string>();
            var idsLock = new object();

            // Query shadow copies sorted oldest -> newest
            string psCmd =
                "-NoProfile -Command \"Get-CimInstance Win32_ShadowCopy | Sort-Object InstallDate | ForEach-Object { $_.ID }\"";

            var queryRes = await RunHiddenCommandWithResultAsync("powershell.exe", psCmd, line =>
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("{") && trimmed.EndsWith("}"))
                {
                    lock (idsLock) { ids.Add(trimmed); }
                }
            }, ct, timeoutSeconds: 120).ConfigureAwait(false);
            EnsureCommandSucceeded(queryRes, "查询系统还原点");

            if (ids.Count <= 1)
            {
                log($"当前共有 {ids.Count} 个系统还原点，已保留最新还原点，无需清理。");
                return CleanOperationResult.Empty;
            }

            int toDelete = ids.Count - 1;
            log($"检测到 {ids.Count} 个还原点，保留最新 1 个，正在删除更早的 {toDelete} 个...");

            int failedCount = 0;
            CommandExecutionResult? lastFailure = null;

            for (int i = 0; i < toDelete; i++)
            {
                ct.ThrowIfCancellationRequested();
                string shadowId = ids[i];
                log($"删除旧还原点：{shadowId}");
                var delRes = await RunHiddenCommandWithResultAsync("vssadmin.exe", $"delete shadows /shadow={shadowId} /quiet", line => log($"[vssadmin] {line}"), ct, timeoutSeconds: 120).ConfigureAwait(false);
                if (!delRes.Succeeded)
                {
                    failedCount++;
                    lastFailure = delRes;
                    log($"   [错误] 删除还原点 {shadowId} 失败（退出码 {delRes.ExitCode}）");
                }
            }

            if (failedCount > 0 && lastFailure != null)
            {
                EnsureCommandSucceeded(lastFailure, $"删除旧还原点（{failedCount}/{toDelete} 项失败）");
            }

            var (afterFree, _) = GetSystemDriveSpace();
            return new CleanOperationResult
            {
                FreedBytes = Math.Max(0, afterFree - beforeFree)
            };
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

        public static async Task<CleanOperationResult> DisableHibernationAsync(Action<string> log, CancellationToken ct)
        {
            long before = GetHiberfilSize();
            if (before == 0) return CleanOperationResult.Empty;

            log("正在执行 powercfg /h off 关闭休眠并移除 hiberfil.sys...");
            var res = await RunHiddenCommandWithResultAsync("powercfg.exe", "/h off", line => log($"[powercfg] {line}"), ct);
            EnsureCommandSucceeded(res, "关闭休眠 (powercfg /h off)");
            long after = GetHiberfilSize();
            return new CleanOperationResult
            {
                AttemptedBytes = before,
                FreedBytes = Math.Max(0, before - after)
            };
        }

        // --- 7. Large File Analyzer (streaming Top-N bounded memory + safe scan skipping core OS dirs) ---
        public static List<LargeFileItem> ScanLargeFiles(long minSizeBytes, int maxResults, bool includeSystemDirs, Action<string>? onProgress, CancellationToken ct)
        {
            if (maxResults <= 0) return new List<LargeFileItem>();

            var topItems = new List<LargeFileItem>(maxResults);
            long minTopSize = 0;
            int minTopIndex = -1;
            int totalMatched = 0;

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
            var progressTimer = Stopwatch.StartNew();

            void RecomputeMinTop()
            {
                minTopIndex = 0;
                minTopSize = topItems[0].SizeBytes;
                for (int i = 1; i < topItems.Count; i++)
                {
                    if (topItems[i].SizeBytes < minTopSize)
                    {
                        minTopSize = topItems[i].SizeBytes;
                        minTopIndex = i;
                    }
                }
            }

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string current = stack.Pop();
                dirsScanned++;
                if (progressTimer.ElapsedMilliseconds >= 150)
                {
                    progressTimer.Restart();
                    onProgress?.Invoke($"已扫描 {dirsScanned} 个目录，命中 {totalMatched} 个大文件（保留 Top {topItems.Count}）...");
                }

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
                            long len = file.Length;
                            if (len < minSizeBytes) continue;

                            totalMatched++;
                            if (topItems.Count < maxResults)
                            {
                                topItems.Add(new LargeFileItem
                                {
                                    FullPath = file.FullName,
                                    FileName = file.Name,
                                    DirectoryPath = file.DirectoryName ?? string.Empty,
                                    SizeBytes = len,
                                    SizeText = FormatBytes(len),
                                    ModifiedText = file.LastWriteTime.ToString("yyyy-MM-dd")
                                });
                                if (topItems.Count == maxResults)
                                    RecomputeMinTop();
                            }
                            else if (len > minTopSize)
                            {
                                topItems[minTopIndex] = new LargeFileItem
                                {
                                    FullPath = file.FullName,
                                    FileName = file.Name,
                                    DirectoryPath = file.DirectoryName ?? string.Empty,
                                    SizeBytes = len,
                                    SizeText = FormatBytes(len),
                                    ModifiedText = file.LastWriteTime.ToString("yyyy-MM-dd")
                                };
                                RecomputeMinTop();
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

            topItems.Sort((a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
            return topItems;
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
