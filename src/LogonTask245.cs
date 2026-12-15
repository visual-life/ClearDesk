using System;
using System.Runtime.InteropServices;
using System.Security;

namespace ClearDesk
{
    // 2.4.5: 开机自启动 through a Task Scheduler task that runs when the current user logs on. Entries under HKCU\...\Run are started by Explorer only after the
    // desktop is up, one after another and with a startup delay; a logon task starts right at logon. The task runs only for this user, without elevation, with
    // normal priority (a task's default priority is "below normal") and without the default 72-hour time limit. Creating it needs no administrator rights.
    internal class LogonTask
    {
        internal const string DefaultName = "ClearDesk 开机启动";
        internal readonly string Name;
        internal string LastError = "";

        internal LogonTask(string name = null) { Name = string.IsNullOrEmpty(name) ? DefaultName : name; }

        static string User()
        {
            using (var id = System.Security.Principal.WindowsIdentity.GetCurrent()) return id.Name;
        }

        /// <summary>The task definition. Only this user's logon starts it.</summary>
        internal static string Xml(string user, string exe, string arguments, string folder)
        {
            Func<string, string> x = s => SecurityElement.Escape(s ?? "");
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\n" +
                " <RegistrationInfo><Author>ClearDesk</Author><Description>登录 Windows 后立即启动 ClearDesk。可在 ClearDesk 设置里关闭。</Description></RegistrationInfo>\n" +
                " <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + x(user) + "</UserId></LogonTrigger></Triggers>\n" +
                " <Principals><Principal id=\"Author\"><UserId>" + x(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>\n" +
                " <Settings>\n" +
                "  <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\n" +
                "  <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\n" +
                "  <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\n" +
                "  <StartWhenAvailable>false</StartWhenAvailable>\n" +
                "  <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\n" +
                "  <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>\n" +
                "  <AllowStartOnDemand>true</AllowStartOnDemand>\n" +
                "  <Enabled>true</Enabled>\n" +
                "  <Hidden>false</Hidden>\n" +
                "  <RunOnlyIfIdle>false</RunOnlyIfIdle>\n" +
                "  <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\n" +
                "  <Priority>4</Priority>\n" +
                " </Settings>\n" +
                " <Actions Context=\"Author\"><Exec><Command>" + x(exe) + "</Command><Arguments>" + x(arguments) + "</Arguments><WorkingDirectory>" + x(folder) + "</WorkingDirectory></Exec></Actions>\n" +
                "</Task>";
        }

        static object Connect()
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type == null) throw new COMException("Task Scheduler is not available.");
            dynamic service = Activator.CreateInstance(type);
            service.Connect();
            return service;
        }

        static void Release(object o) { if (o != null && Marshal.IsComObject(o)) try { Marshal.FinalReleaseComObject(o); } catch { } }

        /// <summary>Reads the task. False when there is none (or the Task Scheduler cannot be reached).</summary>
        internal virtual bool Read(out string exe, out string arguments, out bool enabled)
        {
            exe = arguments = null; enabled = false;
            object service = null;
            try
            {
                service = Connect();
                dynamic folder = ((dynamic)service).GetFolder("\\");
                dynamic task;
                try { task = folder.GetTask(Name); }
                catch (COMException) { return false; }      // not registered
                catch (System.IO.FileNotFoundException) { return false; }
                enabled = (bool)task.Enabled;
                dynamic actions = task.Definition.Actions;
                if ((int)actions.Count >= 1)
                {
                    dynamic action = actions[1];
                    if ((int)action.Type == 0)      // TASK_ACTION_EXEC
                    {
                        exe = ((string)action.Path ?? "").Trim().Trim('"');
                        arguments = (string)action.Arguments ?? "";
                    }
                }
                return true;
            }
            catch (Exception e) { LastError = e.Message; return false; }
            finally { Release(service); }
        }

        /// <summary>Creates or replaces the task, then reads it back.</summary>
        internal virtual bool Write(string exe, string arguments, string folder)
        {
            object service = null;
            try
            {
                service = Connect();
                dynamic root = ((dynamic)service).GetFolder("\\");
                root.RegisterTask(Name, Xml(User(), exe, arguments, folder), 6, null, null, 3, null);      // TASK_CREATE_OR_UPDATE, TASK_LOGON_INTERACTIVE_TOKEN
            }
            catch (Exception e) { LastError = e.Message; return false; }
            finally { Release(service); }
            string back, args; bool enabled;
            return Read(out back, out args, out enabled) && enabled && string.Equals(back, exe, StringComparison.OrdinalIgnoreCase) && args == arguments;
        }

        internal virtual void Delete()
        {
            object service = null;
            try
            {
                service = Connect();
                dynamic root = ((dynamic)service).GetFolder("\\");
                root.DeleteTask(Name, 0);
            }
            catch (Exception e) { LastError = e.Message; }
            finally { Release(service); }
        }
    }
}
