using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Wifi.Windows;

internal static class LoginTask
{
    private static readonly string Sid = WindowsIdentity.GetCurrent().User!.Value;
    private static string Name => "IntelligentWifi-" + Sid;

    private static dynamic Scheduler()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        service.Connect();
        return service;
    }

    public static bool Enabled()
    {
        try { return Scheduler().GetFolder(@"\").GetTask(Name).Enabled; }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException) { return false; }
    }

    public static void Set(bool enabled)
    {
        dynamic service = Scheduler();
        dynamic folder = service.GetFolder(@"\");
        if (!enabled)
        {
            try { folder.DeleteTask(Name, 0); }
            catch (FileNotFoundException) { }
            return;
        }

        dynamic task = service.NewTask(0);
        task.Principal.UserId = Sid;
        task.Principal.LogonType = 3; // Interactive token, no stored password.
        task.Settings.DisallowStartIfOnBatteries = false;
        task.Settings.StopIfGoingOnBatteries = false;
        task.Settings.ExecutionTimeLimit = "PT0S";
        task.Settings.Priority = 4;
        task.Triggers.Create(9).UserId = Sid; // TASK_TRIGGER_LOGON
        dynamic action = task.Actions.Create(0);
        action.Path = Application.ExecutablePath;
        action.Arguments = "--tray";
        folder.RegisterTaskDefinition(Name, task, 6, Sid, null, 3);
    }
}
