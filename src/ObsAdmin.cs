using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DeviceGuard
{
    // Running OBS as administrator gives it GPU priority in Windows (fewer dropped render frames) and lets global hotkeys
    // work reliably over games with anti-cheat. A Scheduled Task with HighestAvailable starts OBS at logon with no UAC prompt;
    // setting up / removing the task and restarting an already-elevated OBS go through a short elevated helper of ClipKeeper itself.
    static class ObsAdmin
    {
        public const string TaskName = "ClipKeeper - OBS";

        static string StartupDir { get { return Environment.GetFolderPath(Environment.SpecialFolder.Startup); } }
        static string BackupDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClipKeeper", "obs-startup-backup"); } }

        public static bool IsSelfElevated()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        // true if a running obs64.exe is elevated (null if OBS is not running)
        public static bool? IsObsElevated()
        {
            var procs = Process.GetProcessesByName("obs64");
            if (procs.Length == 0) return null;
            bool selfAdmin = IsSelfElevated();
            bool elevated = false;
            foreach (var p in procs)
            {
                try
                {
                    if (!selfAdmin)
                    {
                        // a non-elevated process gets Access Denied when opening full handle to an elevated process
                        try { var _ = p.Handle; }
                        catch (Win32Exception) { elevated = true; }
                    }
                    else
                    {
                        elevated = IsProcessElevated(p);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
            return elevated;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(IntPtr tokenHandle, int infoClass, out int info, int infoLen, out int retLen);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);

        static bool IsProcessElevated(Process p)
        {
            IntPtr tok = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(p.Handle, 0x0008 /* TOKEN_QUERY */, out tok)) return false;
                int val, len;
                return GetTokenInformation(tok, 20 /* TokenElevation */, out val, sizeof(int), out len) && val != 0;
            }
            catch { return false; }
            finally { if (tok != IntPtr.Zero) CloseHandle(tok); }
        }

        // XML for schtasks /Create /XML — UTF-16, runs OBS in the user's interactive session as admin with no UAC and no time limit
        public static string BuildTaskXml(string userId, string exe, string args)
        {
            string u = SecurityElement.Escape(userId ?? "");
            string c = SecurityElement.Escape(exe ?? "");
            string a = SecurityElement.Escape(args ?? "");
            string w = SecurityElement.Escape(Path.GetDirectoryName(exe ?? "") ?? "");
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
            sb.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
            sb.AppendLine("  <RegistrationInfo>");
            sb.AppendLine("    <Description>Start OBS Studio as administrator without UAC (managed by ClipKeeper)</Description>");
            sb.AppendLine("  </RegistrationInfo>");
            sb.AppendLine("  <Triggers>");
            sb.AppendLine("    <LogonTrigger>");
            sb.AppendLine("      <Enabled>true</Enabled>");
            sb.AppendLine("      <UserId>" + u + "</UserId>");
            sb.AppendLine("    </LogonTrigger>");
            sb.AppendLine("  </Triggers>");
            sb.AppendLine("  <Principals>");
            sb.AppendLine("    <Principal id=\"Author\">");
            sb.AppendLine("      <UserId>" + u + "</UserId>");
            sb.AppendLine("      <LogonType>InteractiveToken</LogonType>");
            sb.AppendLine("      <RunLevel>HighestAvailable</RunLevel>");
            sb.AppendLine("    </Principal>");
            sb.AppendLine("  </Principals>");
            sb.AppendLine("  <Settings>");
            sb.AppendLine("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>");
            sb.AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
            sb.AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
            sb.AppendLine("    <AllowHardTerminate>false</AllowHardTerminate>");
            sb.AppendLine("    <StartWhenAvailable>false</StartWhenAvailable>");
            sb.AppendLine("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>");
            sb.AppendLine("    <AllowStartOnDemand>true</AllowStartOnDemand>");
            sb.AppendLine("    <Enabled>true</Enabled>");
            sb.AppendLine("    <Hidden>false</Hidden>");
            sb.AppendLine("    <RunOnlyIfIdle>false</RunOnlyIfIdle>");
            sb.AppendLine("    <WakeToRun>false</WakeToRun>");
            sb.AppendLine("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>");
            sb.AppendLine("    <Priority>7</Priority>");
            sb.AppendLine("  </Settings>");
            sb.AppendLine("  <Actions Context=\"Author\">");
            sb.AppendLine("    <Exec>");
            sb.AppendLine("      <Command>" + c + "</Command>");
            if (!string.IsNullOrEmpty(a)) sb.AppendLine("      <Arguments>" + a + "</Arguments>");
            if (!string.IsNullOrEmpty(w)) sb.AppendLine("      <WorkingDirectory>" + w + "</WorkingDirectory>");
            sb.AppendLine("    </Exec>");
            sb.AppendLine("  </Actions>");
            sb.AppendLine("</Task>");
            return sb.ToString();
        }

        public static bool IsTaskInstalled()
        {
            string _;
            return RunSchtasks("/Query /TN \"" + TaskName + "\"", out _) == 0;
        }

        // called from the UI: asks for UAC once and creates or removes the scheduled task
        public static bool TrySet(bool on, string exe, string args, out string err)
        {
            if (on && (string.IsNullOrEmpty(exe) || !File.Exists(exe)))
            {
                err = L.T("obs64.exe was not found — choose it above first", "Не найден obs64.exe — сначала укажи его выше");
                return false;
            }
            if (IsSelfElevated())
            {
                err = on ? EnableHere(exe, args) : DisableHere();
                return err == null;
            }
            string cli = on
                ? "--obs-admin on " + Quote(exe) + " " + Quote(args ?? "")
                : "--obs-admin off";
            return RunElevatedHelper(cli, out err);
        }

        // called from Guard.RestartObs when obs64.exe is elevated and ClipKeeper is not: closes + relaunches OBS in one UAC prompt
        public static bool TryRestartElevated(string exe, string args, out string err)
        {
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                err = L.T("obs64.exe was not found", "Не найден obs64.exe");
                return false;
            }
            if (IsSelfElevated())
            {
                err = RestartHere(exe, args);
                return err == null;
            }
            return RunElevatedHelper("--obs-restart " + Quote(exe) + " " + Quote(args ?? ""), out err);
        }

        // CLI entry points for the elevated helper process
        public static int HandleCli(string[] args)
        {
            string mode = args[0];
            string errFile = args.Length > 1 ? args[args.Length - 1] : null;
            string err = null;
            try
            {
                if (mode == "--obs-admin")
                {
                    if (args.Length >= 4 && args[1] == "on") err = EnableHere(args[2], args[3]);
                    else if (args.Length >= 2 && args[1] == "off") err = DisableHere();
                    else err = "bad arguments";
                }
                else if (mode == "--obs-restart")
                {
                    if (args.Length >= 3) err = RestartHere(args[1], args[2]);
                    else err = "bad arguments";
                }
            }
            catch (Exception ex) { err = ex.Message; }
            if (!string.IsNullOrEmpty(errFile))
                try { File.WriteAllText(errFile, err ?? "", Encoding.UTF8); } catch { }
            return err == null ? 0 : 1;
        }

        static string EnableHere(string exe, string args)
        {
            string user = WindowsIdentity.GetCurrent().Name;
            string xml = BuildTaskXml(user, exe, args);
            string tmp = Path.Combine(Path.GetTempPath(), "clipkeeper-obs-task-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(tmp, xml, Encoding.Unicode);
                string output;
                int code = RunSchtasks("/Create /TN \"" + TaskName + "\" /XML \"" + tmp + "\" /F", out output);
                if (code != 0) return string.IsNullOrWhiteSpace(output) ? "schtasks exit " + code : output.Trim();
            }
            finally { try { File.Delete(tmp); } catch { } }
            MoveStartupShortcuts(StartupDir, BackupDir);
            Log.Write("OBS admin task created for " + exe);
            return null;
        }

        static string DisableHere()
        {
            string output;
            int code = RunSchtasks("/Delete /TN \"" + TaskName + "\" /F", out output);
            // ignore "not found" if the task was already removed manually
            if (code != 0 && IsTaskInstalled())
                return string.IsNullOrWhiteSpace(output) ? "schtasks exit " + code : output.Trim();
            RestoreStartupShortcuts(StartupDir, BackupDir);
            Log.Write("OBS admin task removed");
            return null;
        }

        static string RestartHere(string exe, string args)
        {
            foreach (var p in Process.GetProcessesByName("obs64"))
            {
                try
                {
                    bool asked = false;
                    try { asked = p.CloseMainWindow(); } catch { }
                    var started = DateTime.Now;
                    bool exited = false;
                    while ((DateTime.Now - started).TotalSeconds < (asked ? 8 : 2))
                    {
                        if (p.WaitForExit(200)) { exited = true; break; }
                    }
                    if (!exited) { try { p.Kill(); p.WaitForExit(10000); } catch { } }
                }
                catch { }
                finally { p.Dispose(); }
            }
            for (int i = 0; i < 40 && ObsScript.ObsRunning(); i++) Thread.Sleep(250);
            if (!ObsScript.ObsRunning()) ObsFix.ClearCrashMarks(ObsFix.SentinelDir);
            Process.Start(new ProcessStartInfo(exe, args ?? "")
            {
                WorkingDirectory = Path.GetDirectoryName(exe),
                UseShellExecute = true,
            });
            return null;
        }

        // move Startup\*.lnk pointing to obs64.exe out of the way so OBS does not launch twice at logon
        public static int MoveStartupShortcuts(string startupDir, string backupDir)
        {
            int moved = 0;
            if (string.IsNullOrEmpty(startupDir) || !Directory.Exists(startupDir)) return 0;
            foreach (var lnk in Directory.GetFiles(startupDir, "*.lnk"))
            {
                string target = ShortcutTarget(lnk);
                if (target == null || !Path.GetFileName(target).Equals("obs64.exe", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    Directory.CreateDirectory(backupDir);
                    string dst = Path.Combine(backupDir, Path.GetFileName(lnk));
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Move(lnk, dst);
                    moved++;
                }
                catch (Exception ex) { Log.Write("OBS startup shortcut backup: " + ex.Message); }
            }
            return moved;
        }

        public static int RestoreStartupShortcuts(string startupDir, string backupDir)
        {
            int restored = 0;
            if (string.IsNullOrEmpty(backupDir) || !Directory.Exists(backupDir)) return 0;
            foreach (var lnk in Directory.GetFiles(backupDir, "*.lnk"))
            {
                try
                {
                    Directory.CreateDirectory(startupDir);
                    string dst = Path.Combine(startupDir, Path.GetFileName(lnk));
                    if (!File.Exists(dst)) File.Move(lnk, dst);
                    else File.Delete(lnk);
                    restored++;
                }
                catch (Exception ex) { Log.Write("OBS startup shortcut restore: " + ex.Message); }
            }
            return restored;
        }

        static string ShortcutTarget(string lnk)
        {
            try
            {
                var t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return null;
                object shell = Activator.CreateInstance(t);
                try
                {
                    object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                    if (sc == null) return null;
                    try { return sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null) as string; }
                    finally { Marshal.FinalReleaseComObject(sc); }
                }
                finally { Marshal.FinalReleaseComObject(shell); }
            }
            catch { return null; }
        }

        static bool RunElevatedHelper(string cli, out string err)
        {
            err = null;
            string errFile = Path.Combine(Path.GetTempPath(), "clipkeeper-elev-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                var psi = new ProcessStartInfo(Application.ExecutablePath, cli + " " + Quote(errFile))
                {
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) { err = L.T("Could not start the administrator helper", "Не удалось запустить помощник с правами администратора"); return false; }
                    if (!p.WaitForExit(30000)) { err = L.T("Timed out waiting for the administrator helper", "Истекло время ожидания операции"); return false; }
                    string msg = File.Exists(errFile) ? File.ReadAllText(errFile, Encoding.UTF8).Trim() : "";
                    if (p.ExitCode != 0)
                    {
                        err = string.IsNullOrEmpty(msg) ? L.T("Operation failed", "Не удалось выполнить операцию") : msg;
                        return false;
                    }
                    return true;
                }
            }
            catch (Win32Exception ex)
            {
                err = ex.NativeErrorCode == 1223
                    ? L.T("Cancelled at the administrator prompt", "Отменено в окне запроса прав администратора")
                    : ex.Message;
                return false;
            }
            catch (Exception ex) { err = ex.Message; return false; }
            finally { try { File.Delete(errFile); } catch { } }
        }

        static int RunSchtasks(string args, out string output)
        {
            output = "";
            try
            {
                using (var p = Process.Start(new ProcessStartInfo("schtasks.exe", args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                }))
                {
                    if (p == null) return -1;
                    string so = p.StandardOutput.ReadToEnd();
                    string se = p.StandardError.ReadToEnd();
                    p.WaitForExit(10000);
                    output = string.IsNullOrWhiteSpace(se) ? so : se;
                    return p.ExitCode;
                }
            }
            catch (Exception ex) { output = ex.Message; return -1; }
        }

        static string Quote(string s) { return "\"" + (s ?? "").Replace("\"", "\\\"") + "\""; }

        public static void Test(Action<bool, string> check)
        {
            string xml = BuildTaskXml(@"PC\User & <1>", @"C:\Program Files\obs-studio\bin\64bit\obs64.exe", "--startreplaybuffer --disable-shutdown-check");
            check(xml.Contains("<RunLevel>HighestAvailable</RunLevel>") &&
                  xml.Contains("<LogonType>InteractiveToken</LogonType>") &&
                  xml.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>") &&
                  xml.Contains("<WorkingDirectory>C:\\Program Files\\obs-studio\\bin\\64bit</WorkingDirectory>") &&
                  xml.Contains("<UserId>PC\\User &amp; &lt;1&gt;</UserId>") &&
                  xml.Contains("<Arguments>--startreplaybuffer --disable-shutdown-check</Arguments>"),
                  "OBS admin: scheduled task XML has HighestAvailable, InteractiveToken, PT0S, working dir and escaped values");
        }
    }
}
