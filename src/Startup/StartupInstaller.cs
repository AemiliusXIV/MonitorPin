using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Windows.Forms;

namespace MonitorPin.Startup;

/// <summary>
/// Registers MonitorPin as an elevated logon task, so it starts at
/// login with highest privileges and no UAC prompt. Creating such a task needs
/// admin, so the toggle relaunches the app elevated to do the actual work.
/// </summary>
public static class StartupInstaller
{
    public const string TaskName = "MonitorPin";

    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static bool IsInstalled()
    {
        var (exit, _) = RunSchtasks($"/query /TN \"{TaskName}\"");
        return exit == 0;
    }

    /// <summary>Create the logon task. Requires the current process to be elevated.</summary>
    public static bool Install(string exePath) => Register(exePath, CreateOrUpdate);

    private const int ValidateOnly = 1;
    private const int CreateOrUpdate = 6;
    private const int InteractiveToken = 3;

    /// <summary>
    /// Goes through the Task Scheduler itself because schtasks can't set everything
    /// we need: left alone, Windows ends a task after three days and skips it on
    /// battery power.
    /// </summary>
    private static bool Register(string exePath, int mode)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type == null) return false;
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            service.GetFolder("\\").RegisterTask(TaskName, TaskXml(exePath), mode, null, null, InteractiveToken, null);
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Log.Line($"[startup] couldn't register the logon task: {ex.Message}");
            return false;
        }
    }

    internal static bool IsTaskValid(string exePath) => Register(exePath, ValidateOnly);

    private static string TaskXml(string exePath)
    {
        string user = SecurityElement.Escape(WindowsIdentity.GetCurrent().Name)!;
        return $"""
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{user}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exePath)}</Command></Exec></Actions>
            </Task>
            """;
    }

    public static bool Uninstall()
    {
        var (exit, _) = RunSchtasks($"/delete /TN \"{TaskName}\" /F");
        return exit == 0;
    }

    /// <summary>
    /// Toggle from the UI. If we aren't elevated, relaunch ourselves elevated to
    /// perform the schtasks change, then return (the elevated instance exits).
    /// </summary>
    public static bool RequestSetEnabled(bool enabled, string exePath)
    {
        if (IsElevated())
            return enabled ? Install(exePath) : Uninstall();

        return RelaunchElevated(enabled ? "--install-task" : "--uninstall-task");
    }

    private static bool RelaunchElevated(string arg)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? Application.ExecutablePath,
                Arguments = arg,
                UseShellExecute = true,
                Verb = "runas", // UAC prompt for this one-off elevated action
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(15000);
            return p?.ExitCode == 0;
        }
        catch
        {
            // User declined the UAC prompt, or launch failed.
            return false;
        }
    }

    private static (int exitCode, string output) RunSchtasks(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return (p.ExitCode, output);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
