using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using DesktopChecklist.Services.Interfaces;
using Microsoft.Win32;

namespace DesktopChecklist.Services.Implementations
{
    public class StartupService : IStartupService
    {
        private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string ApprovedKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        private const string ValueName = "DesktopChecklistApp";
        private const string TaskName = "DesktopChecklist_AutoStart";
        private const string ShortcutFileName = "DesktopChecklist.lnk";

        public static string StartMenuShortcutPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), ShortcutFileName);

        private static string GetCurrentExePath()
        {
            string exePath = DesktopChecklist.Core.Helpers.Compat.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                exePath = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath) ||
                exePath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                return null;
            return exePath;
        }

        public static void EnsureStartMenuShortcut()
        {
            try
            {
                if (Debugger.IsAttached) return;
                string exePath = GetCurrentExePath();
                if (string.IsNullOrEmpty(exePath)) return;

                string lnkPath = StartMenuShortcutPath;
                string dir = Path.GetDirectoryName(lnkPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;

                object shellObj = Activator.CreateInstance(shellType);
                object shortcutObj = null;
                try
                {
                    dynamic shell = shellObj;
                    shortcutObj = shell.CreateShortcut(lnkPath);
                    dynamic shortcut = shortcutObj;
                    string workDir = Path.GetDirectoryName(exePath) ?? string.Empty;

                    if (File.Exists(lnkPath) &&
                        string.Equals(shortcut.TargetPath as string, exePath, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(shortcut.WorkingDirectory as string, workDir, StringComparison.OrdinalIgnoreCase))
                        return;

                    shortcut.TargetPath = exePath;
                    shortcut.WorkingDirectory = workDir;
                    shortcut.Description = "Desktop Checklist & Sticky Notes";
                    shortcut.IconLocation = $"{exePath},0";
                    shortcut.Save();
                }
                finally
                {
                    if (shortcutObj != null) try { Marshal.ReleaseComObject(shortcutObj); } catch { }
                    if (shellObj != null) try { Marshal.ReleaseComObject(shellObj); } catch { }
                }
            }
            catch { }
        }

        public void ConfigureStartup(string storageFolder)
        {
            Task.Run(() =>
            {
                try
                {
                    string startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                    string cmdPath = Path.Combine(startupFolder, "DesktopChecklistStartup.cmd");
                    if (File.Exists(cmdPath)) File.Delete(cmdPath);

                    using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
                    key?.DeleteValue("DesktopChecklistWatcher", false);
                    key?.DeleteValue("AppleChecklistWatcher", false);

                    string exe = GetCurrentExePath();
                    if (string.IsNullOrEmpty(exe)) return;

                    // If already registered properly for this exact exe, keep untouched (safe on non-admin boot)
                    if (IsScheduledTaskPointingTo(exe))
                    {
                        RemoveRunKey();
                        return;
                    }

                    // Auto-upgrade stale Run key or old task path to current exe
                    if (IsAutostartEnabled())
                    {
                        SetAutostart(true);
                    }
                }
                catch { }
            });
        }

        public bool IsAutostartEnabled()
        {
            if (IsScheduledTaskEnabled()) return true;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                return key?.GetValue(ValueName) is string val && !string.IsNullOrWhiteSpace(val);
            }
            catch { return false; }
        }

        public void SetAutostart(bool enabled)
        {
            if (!enabled)
            {
                DeleteScheduledTask();
                RemoveRunKey();
                return;
            }

            string exe = GetCurrentExePath();
            if (string.IsNullOrEmpty(exe)) return;

            if (TryRegisterScheduledTask(exe))
            {
                RemoveRunKey();
                return;
            }

            // Fallback for non-admin sessions where Logon task creation is restricted
            try
            {
                using var runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
                runKey?.SetValue(ValueName, $"\"{exe}\"");
                using var appKey = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath, writable: true);
                appKey?.DeleteValue(ValueName, false);
            }
            catch { }
        }

        private static bool TryRegisterScheduledTask(string exePath)
        {
            string errLog = Path.Combine(Path.GetTempPath(), "DesktopChecklist_StartupError.txt");
            object svcObj = null;
            try
            {
                Type t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return false;

                string userId = string.IsNullOrWhiteSpace(Environment.UserDomainName)
                    ? Environment.UserName
                    : $"{Environment.UserDomainName}\\{Environment.UserName}";

                svcObj = Activator.CreateInstance(t);
                dynamic svc = svcObj;
                svc.Connect();
                dynamic root = svc.GetFolder("\\");
                dynamic task = svc.NewTask(0);

                task.RegistrationInfo.Description = "Reliably launch DesktopChecklist after Windows logon";
                task.Principal.UserId = userId;
                task.Principal.LogonType = 3; // TASK_LOGON_INTERACTIVE_TOKEN
                task.Principal.RunLevel = 0;  // Standard user (no UAC prompt)

                task.Settings.Enabled = true;
                task.Settings.DisallowStartIfOnBatteries = false;
                task.Settings.StopIfGoingOnBatteries = false;
                task.Settings.StartWhenAvailable = true;
                task.Settings.ExecutionTimeLimit = "PT0S";
                task.Settings.MultipleInstances = 2; // Ignore new if already running
                task.Settings.RestartCount = 3;
                task.Settings.RestartInterval = "PT1M";

                dynamic trigger = task.Triggers.Create(9); // TASK_TRIGGER_LOGON
                trigger.UserId = userId;
                trigger.Delay = "PT5S";
                trigger.Enabled = true;

                dynamic action = task.Actions.Create(0); // TASK_ACTION_EXEC
                action.Path = exePath;
                action.WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty;

                root.RegisterTaskDefinition(TaskName, task, 6, userId, null, 3, null);
                try { if (File.Exists(errLog)) File.Delete(errLog); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(errLog, ex.ToString()); } catch { }
                return false;
            }
            finally
            {
                if (svcObj != null) try { Marshal.ReleaseComObject(svcObj); } catch { }
            }
        }

        private static bool IsScheduledTaskEnabled()
        {
            object svcObj = null;
            try
            {
                Type t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return false;
                svcObj = Activator.CreateInstance(t);
                dynamic svc = svcObj;
                svc.Connect();
                dynamic root = svc.GetFolder("\\");
                dynamic task = root.GetTask(TaskName);
                return task != null && (bool)task.Enabled;
            }
            catch { return false; }
            finally
            {
                if (svcObj != null) try { Marshal.ReleaseComObject(svcObj); } catch { }
            }
        }

        private static bool IsScheduledTaskPointingTo(string exePath)
        {
            object svcObj = null;
            try
            {
                Type t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return false;
                svcObj = Activator.CreateInstance(t);
                dynamic svc = svcObj;
                svc.Connect();
                dynamic root = svc.GetFolder("\\");
                dynamic task = root.GetTask(TaskName);
                if (task == null || !(bool)task.Enabled) return false;
                dynamic actions = task.Definition.Actions;
                if ((int)actions.Count < 1) return false;
                dynamic action = actions.Item(1);
                string existing = ((string)action.Path ?? string.Empty).Trim('"');
                return string.Equals(existing, exePath, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
            finally
            {
                if (svcObj != null) try { Marshal.ReleaseComObject(svcObj); } catch { }
            }
        }

        private static void DeleteScheduledTask()
        {
            object svcObj = null;
            try
            {
                Type t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return;
                svcObj = Activator.CreateInstance(t);
                dynamic svc = svcObj;
                svc.Connect();
                dynamic root = svc.GetFolder("\\");
                root.DeleteTask(TaskName, 0);
            }
            catch { }
            finally
            {
                if (svcObj != null) try { Marshal.ReleaseComObject(svcObj); } catch { }
            }
        }

        private static void RemoveRunKey()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
                key?.DeleteValue(ValueName, false);
            }
            catch { }
        }
    }
}