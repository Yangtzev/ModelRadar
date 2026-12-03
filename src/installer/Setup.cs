using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ModelRadarSetup
{
    internal static class Setup
    {
        internal const string ProductName = "模型智商雷达";
        internal const string StartupName = "ModelRadar";
        internal const string UninstallName = "卸载程序.exe";
        internal const string AppFileName = "ModelRadar.exe";
        private const string Resource = "ModelRadar.Payload";
        private const string WorkerPrefix = "ModelRadar.Uninstall-";
        private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ModelRadar";
        private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        internal static string Version
        {
            get { return Assembly.GetExecutingAssembly().GetName().Version.ToString(3); }
        }

        internal static string InstallDirectory
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", StartupName); }
        }

        internal static string AppPath
        {
            get { return Path.Combine(InstallDirectory, AppFileName); }
        }

        private static string ShortcutPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), ProductName + ".lnk"); }
        }

        private static string UninstallPath
        {
            get { return Path.Combine(InstallDirectory, UninstallName); }
        }

        [STAThread]
        internal static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--verify-payload")
            {
                using (Stream stream = OpenPayload())
                {
                    return stream != null && stream.Length >= 512 && stream.ReadByte() == 'M' && stream.ReadByte() == 'Z' ? 0 : 1;
                }
            }

            bool uninstalling = args.Length == 2 && args[0] == "--uninstall-worker" && IsTemporaryWorker(Application.ExecutablePath);
            try
            {
                if ((args.Length == 1 && args[0] == "--uninstall") ||
                    (args.Length == 0 && string.Equals(Application.ExecutablePath, UninstallPath, StringComparison.OrdinalIgnoreCase)))
                {
                    LaunchUninstallWorker();
                    return 0;
                }

                if (uninstalling)
                {
                    int parentId;
                    if (!int.TryParse(args[1], out parentId))
                    {
                        return 1;
                    }
                    WaitForLauncher(parentId);
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                string userSid;
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    userSid = identity.User.Value;
                }
                using (Mutex setupMutex = new Mutex(false, @"Local\ModelRadar.Setup." + userSid))
                {
                    if (!EnterMutex(setupMutex))
                    {
                        MessageBox.Show("已经有一个安装或卸载窗口打开。", ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return 1;
                    }
                    try
                    {
                        using (SetupWindow window = new SetupWindow(uninstalling))
                        {
                            Application.Run(window);
                        }
                    }
                    finally
                    {
                        setupMutex.ReleaseMutex();
                    }
                }
                return 0;
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, ProductName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            finally
            {
                if (uninstalling)
                {
                    BestEffort(delegate { RemoveTemporaryWorker(Application.ExecutablePath); });
                }
            }
        }

        private static bool EnterMutex(Mutex mutex)
        {
            try { return mutex.WaitOne(0); }
            catch (AbandonedMutexException) { return true; }
        }

        internal static void Install()
        {
            Directory.CreateDirectory(InstallDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(ShortcutPath));
            FileChange app = new FileChange(AppPath);
            FileChange uninstaller = new FileChange(UninstallPath);
            FileChange shortcut = new FileChange(ShortcutPath);
            FileChange[] changes = { app, uninstaller, shortcut };
            RegistryState previousRegistration = RegistryState.Read(UninstallKey);
            bool registrationStarted = false;
            try
            {
                using (Stream payload = OpenPayload())
                using (Stream file = File.Create(app.StagePath))
                {
                    payload.CopyTo(file);
                }
                File.Copy(Application.ExecutablePath, uninstaller.StagePath);
                Shortcut.Create(shortcut.StagePath, AppPath, InstallDirectory, ProductName);
                CloseInstalledApp();
                foreach (FileChange change in changes)
                {
                    change.Replace();
                }
                registrationStarted = true;
                RegisterUninstaller();
            }
            catch
            {
                if (registrationStarted)
                {
                    BestEffort(previousRegistration.Restore);
                }
                RollBack(changes);
                throw;
            }
            foreach (FileChange change in changes)
            {
                change.CleanUp(true);
            }
        }

        internal static void Uninstall()
        {
            CloseInstalledApp();
            FileChange[] changes = { new FileChange(AppPath), new FileChange(UninstallPath), new FileChange(ShortcutPath) };
            RegistryState previousRegistration = RegistryState.Read(UninstallKey);
            bool registrationStarted = false;
            try
            {
                foreach (FileChange change in changes)
                {
                    change.Remove();
                }
                registrationStarted = true;
                Registry.CurrentUser.DeleteSubKey(UninstallKey, false);
                using (RegistryKey startup = Registry.CurrentUser.OpenSubKey(StartupKey, true))
                {
                    if (startup != null)
                    {
                        startup.DeleteValue(StartupName, false);
                    }
                }
            }
            catch
            {
                if (registrationStarted)
                {
                    BestEffort(previousRegistration.Restore);
                }
                RollBack(changes);
                throw;
            }
            foreach (FileChange change in changes)
            {
                change.CleanUp(true);
            }
            BestEffort(delegate { Directory.Delete(InstallDirectory, false); });
        }

        internal static void LaunchApp()
        {
            using (Process process = Process.Start(new ProcessStartInfo(AppPath) { WorkingDirectory = InstallDirectory, UseShellExecute = false })) { }
        }

        private static Stream OpenPayload()
        {
            return Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource);
        }

        private static void RegisterUninstaller()
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                key.SetValue("DisplayName", ProductName);
                key.SetValue("DisplayVersion", Version);
                key.SetValue("Publisher", "Model Radar");
                key.SetValue("DisplayIcon", Quote(AppPath) + ",0");
                key.SetValue("InstallLocation", InstallDirectory);
                key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
                key.SetValue("UninstallString", Quote(UninstallPath) + " --uninstall");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                long bytes = new FileInfo(AppPath).Length + new FileInfo(UninstallPath).Length;
                key.SetValue("EstimatedSize", (int)((bytes + 1023) / 1024), RegistryValueKind.DWord);
            }
        }

        private static void CloseInstalledApp()
        {
            Process[] candidates = Process.GetProcessesByName(StartupName);
            try
            {
                List<Process> running = new List<Process>();
                foreach (Process candidate in candidates)
                {
                    if (RunsInstalledApp(candidate)) { running.Add(candidate); }
                }
                if (running.Count == 0) { return; }

                using (Process signal = Process.Start(new ProcessStartInfo(AppPath, "--quit")
                {
                    WorkingDirectory = InstallDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }))
                {
                    if (signal != null) { signal.WaitForExit(2000); }
                }

                Stopwatch timeout = Stopwatch.StartNew();
                foreach (Process process in running)
                {
                    int remaining = Math.Max(0, 8000 - (int)timeout.ElapsedMilliseconds);
                    if (!process.WaitForExit(remaining))
                    {
                        throw new IOException("托盘工具仍在运行。请从托盘菜单退出后重试。");
                    }
                }
            }
            finally
            {
                foreach (Process candidate in candidates) { candidate.Dispose(); }
            }
        }

        private static bool RunsInstalledApp(Process process)
        {
            try { return string.Equals(process.MainModule.FileName, AppPath, StringComparison.OrdinalIgnoreCase); }
            catch (Win32Exception) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        private static void RollBack(FileChange[] changes)
        {
            for (int index = changes.Length - 1; index >= 0; index--)
            {
                FileChange change = changes[index];
                BestEffort(change.Undo);
                change.CleanUp(false);
            }
        }

        internal static void BestEffort(Action action)
        {
            try { action(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
        }

        private static string Quote(string path)
        {
            return "\"" + path + "\"";
        }

        private static void LaunchUninstallWorker()
        {
            string worker = Path.Combine(Path.GetTempPath(), WorkerPrefix + Guid.NewGuid().ToString("N") + ".exe");
            File.Copy(Application.ExecutablePath, worker);
            try
            {
                using (Process self = Process.GetCurrentProcess())
                using (Process child = Process.Start(new ProcessStartInfo(worker, "--uninstall-worker " + self.Id)
                {
                    WorkingDirectory = Path.GetTempPath(),
                    UseShellExecute = false
                })) { }
            }
            catch
            {
                BestEffort(delegate { File.Delete(worker); });
                throw;
            }
        }

        private static void WaitForLauncher(int processId)
        {
            try
            {
                using (Process parent = Process.GetProcessById(processId)) { parent.WaitForExit(5000); }
            }
            catch (ArgumentException) { }
        }

        private static bool IsTemporaryWorker(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            Guid suffix;
            return name.StartsWith(WorkerPrefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(name.Substring(WorkerPrefix.Length), "N", out suffix) &&
                string.Equals(Path.GetDirectoryName(path).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        }

        internal static void RemoveTemporaryWorker(string path)
        {
            if (!IsTemporaryWorker(path)) { return; }
            const string deleteAfterExit = @"
                $worker = $env:MODELRADAR_SETUP_WORKER;
                if ([IO.Path]::GetDirectoryName($worker).TrimEnd('\') -ne [IO.Path]::GetTempPath().TrimEnd('\')) { exit 2 };
                if ([IO.Path]::GetFileName($worker) -notmatch '^ModelRadar\.Uninstall-[a-f0-9]{32}\.exe$') { exit 2 };
                Wait-Process -Id ([int]$env:MODELRADAR_SETUP_WORKER_PID) -Timeout 15 -ErrorAction SilentlyContinue;
                Remove-Item -LiteralPath $worker -Force -ErrorAction SilentlyContinue
            ";
            string powerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            ProcessStartInfo cleanup = new ProcessStartInfo(powerShell, "-NoProfile -NoLogo -NonInteractive -Command \"" + deleteAfterExit + "\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            cleanup.EnvironmentVariables["MODELRADAR_SETUP_WORKER"] = path;
            using (Process self = Process.GetCurrentProcess())
            {
                cleanup.EnvironmentVariables["MODELRADAR_SETUP_WORKER_PID"] = self.Id.ToString(CultureInfo.InvariantCulture);
            }
            try { using (Process process = Process.Start(cleanup)) { } }
            catch (Win32Exception) { }
        }

        private sealed class RegistryState
        {
            private readonly string path;
            private readonly List<Tuple<string, object, RegistryValueKind>> values;

            private RegistryState(string path, List<Tuple<string, object, RegistryValueKind>> values)
            {
                this.path = path;
                this.values = values;
            }

            internal static RegistryState Read(string path)
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(path))
                {
                    if (key == null) { return new RegistryState(path, null); }
                    List<Tuple<string, object, RegistryValueKind>> values = new List<Tuple<string, object, RegistryValueKind>>();
                    foreach (string name in key.GetValueNames())
                    {
                        values.Add(Tuple.Create(name, key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), key.GetValueKind(name)));
                    }
                    return new RegistryState(path, values);
                }
            }

            internal void Restore()
            {
                Registry.CurrentUser.DeleteSubKey(path, false);
                if (values == null) { return; }
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(path))
                {
                    foreach (Tuple<string, object, RegistryValueKind> value in values)
                    {
                        key.SetValue(value.Item1, value.Item2, value.Item3);
                    }
                }
            }
        }
    }

    internal sealed class FileChange
    {
        private readonly string destination;
        private readonly string backup;
        private bool changed;
        private bool hadOriginal;

        internal FileChange(string destination)
        {
            this.destination = destination;
            string transaction = "." + Guid.NewGuid().ToString("N");
            StagePath = destination + transaction + ".new" + Path.GetExtension(destination);
            backup = destination + transaction + ".old";
        }

        internal string StagePath { get; private set; }

        internal void Replace()
        {
            hadOriginal = File.Exists(destination);
            if (hadOriginal) { File.Replace(StagePath, destination, backup, true); }
            else { File.Move(StagePath, destination); }
            changed = true;
        }

        internal void Remove()
        {
            if (!File.Exists(destination)) { return; }
            hadOriginal = true;
            File.Move(destination, backup);
            changed = true;
        }

        internal void Undo()
        {
            if (!changed) { return; }
            if (!hadOriginal) { File.Delete(destination); }
            else if (File.Exists(destination)) { File.Replace(backup, destination, null, true); }
            else { File.Move(backup, destination); }
            changed = false;
        }

        internal void CleanUp(bool committed)
        {
            Setup.BestEffort(delegate { File.Delete(StagePath); });
            if (committed) { Setup.BestEffort(delegate { File.Delete(backup); }); }
        }
    }

    internal static class Shortcut
    {
        internal static void Create(string path, string target, string directory, string description)
        {
            object shortcut = new ShellLink();
            try
            {
                IShellLink link = (IShellLink)shortcut;
                link.SetPath(target);
                link.SetWorkingDirectory(directory);
                link.SetDescription(description);
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)shortcut).Save(path, true);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shortcut);
            }
        }

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLink { }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLink
        {
            void GetPath(IntPtr file, int size, IntPtr findData, uint flags);
            void GetIDList(out IntPtr identifiers);
            void SetIDList(IntPtr identifiers);
            void GetDescription(IntPtr name, int size);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
            void GetWorkingDirectory(IntPtr directory, int size);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
            void GetArguments(IntPtr arguments, int size);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
            void GetHotkey(out short hotkey);
            void SetHotkey(short hotkey);
            void GetShowCmd(out int command);
            void SetShowCmd(int command);
            void GetIconLocation(IntPtr iconPath, int size, out int iconIndex);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
            void Resolve(IntPtr window, uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
        }
    }
}
