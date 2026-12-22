using System;
using System.Diagnostics;
using System.Reflection;
using System.Security.Principal;

namespace CDesk
{
    /// <summary>
    /// 以「提权令牌 + 指定会话」启动程序，全程不弹 UAC。
    ///
    /// 做法照搬 BetterGI 的 ChildSessionProcessLauncher：
    ///   1. 用任务计划 COM 接口建一个**临时任务**，主身份 = 当前账户、
    ///      LogonType = InteractiveToken、RunLevel = Highest（最高权限，注册时不校验密码）；
    ///   2. 用 <c>RunEx(null, TASK_RUN_USE_SESSION_ID, 子会话号, null)</c> 启动它，
    ///      任务服务会在**指定的那个会话**里以提权令牌起进程；
    ///   3. 立刻删掉临时任务。
    ///
    /// 为什么比 runas 好：<c>runas</c> 会弹 UAC 同意框，而同意框在安全桌面，
    /// 串流只能抓到交互桌面 —— 在 Moonlight 里就是"卡住/黑屏"。
    /// 这条路根本不产生同意框，所以分身的画面里不会卡。
    ///
    /// 注意：任务计划 COM 是后期绑定（Type.InvokeMember），不需要 interop 程序集。
    /// </summary>
    internal static class ElevatedLaunch
    {
        private const int TaskCreateOrUpdate = 6;
        private const int TaskLogonInteractiveToken = 3;
        private const int TaskRunLevelHighest = 1;
        private const int TaskActionExecute = 0;
        private const int TaskRunUseSessionId = 0x4;   // 官方值就是 0x4；写成 0x2 会变成 IGNORE_CONSTRAINTS，进程落在调用方会话

        private const BindingFlags Get = BindingFlags.GetProperty;
        private const BindingFlags Set = BindingFlags.SetProperty;
        private const BindingFlags Call = BindingFlags.InvokeMethod;

        /// <summary>
        /// 以<b>另一个账户</b>的身份把程序放进它的会话里运行。
        ///
        /// 用 "Interactive" 登录类型注册任务时**不需要密码**——条件是那个用户已经登录，
        /// 而我们要注入的正是它的会话，所以条件天然满足。RunLevel=Highest 让它以提权令牌运行，
        /// 于是既不用要密码，也不弹 UAC。这就是从 session 0 维护交互会话的办法。
        /// </summary>
        internal static int RunAsLoggedOnUser(string account, uint sessionId,
            string executable, string arguments, string workingDirectory)
        {
            return RunCore(executable, arguments, workingDirectory, sessionId, account, true);
        }

        /// <summary>
        /// 在指定会话里以提权身份启动程序。成功返回进程号（拿不到时为 0）。
        /// </summary>
        internal static int Run(string executable, string arguments, string workingDirectory, uint sessionId, string expectedAccount)
        {
            String account;
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                account = identity.Name;

            if (!string.Equals(Normalize(account), Normalize(expectedAccount), StringComparison.OrdinalIgnoreCase))
            {
                // 任务只能把进程放进"任务主身份自己的"会话里。跨账户时（控制台 yzm、分身 wu2）
                // 这条路走不通——那时候该用默认的 `cdesk launch`，由分身里那个提权助手启动。
                throw new InvalidOperationException(
                    "提权任务只能启动到同一账户的会话：当前 " + account + "，分身 " + expectedAccount
                    + "。跨账户请用默认启动：cdesk launch \"" + executable
                    + "\"（分身里的助手本身就是管理员，效果一样且不弹 UAC）。");
            }

            return RunCore(executable, arguments, workingDirectory, sessionId, account, false);
        }

        /// <summary>注册临时任务并 RunEx 到指定会话；<paramref name="foreignAccount"/> 时不校验当前账户。</summary>
        private static int RunCore(string executable, string arguments, string workingDirectory,
            uint sessionId, string account, bool foreignAccount)
        {
            Type schedulerType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedulerType == null)
                throw new InvalidOperationException("这个系统没有提供任务计划程序服务（Schedule.Service）。");

            string taskName = "cdesk-elevated-" + Guid.NewGuid().ToString("N");
            object scheduler = null;
            object root = null;
            bool registered = false;
            try
            {
                scheduler = Activator.CreateInstance(schedulerType);
                Invoke(scheduler, "Connect");

                root = Invoke(scheduler, "GetFolder", "\\");
                object definition = Invoke(scheduler, "NewTask", 0);

                object info = GetProperty(definition, "RegistrationInfo");
                SetProperty(info, "Author", "cdesk");
                SetProperty(info, "Description", "cdesk 在子会话里以管理员身份启动程序");

                object settings = GetProperty(definition, "Settings");
                SetProperty(settings, "Enabled", true);
                SetProperty(settings, "Hidden", true);
                SetProperty(settings, "AllowDemandStart", true);
                SetProperty(settings, "DisallowStartIfOnBatteries", false);
                SetProperty(settings, "StopIfGoingOnBatteries", false);
                SetProperty(settings, "ExecutionTimeLimit", "PT0S");

                object principal = GetProperty(definition, "Principal");
                SetProperty(principal, "UserId", account);
                SetProperty(principal, "LogonType", TaskLogonInteractiveToken);
                SetProperty(principal, "RunLevel", TaskRunLevelHighest);

                object actions = GetProperty(definition, "Actions");
                object action = Invoke(actions, "Create", TaskActionExecute);
                SetProperty(action, "Path", executable);
                SetProperty(action, "Arguments", arguments ?? "");
                if (!string.IsNullOrEmpty(workingDirectory)) SetProperty(action, "WorkingDirectory", workingDirectory);

                object task = Invoke(root, "RegisterTaskDefinition",
                    taskName, definition, TaskCreateOrUpdate, account, null, TaskLogonInteractiveToken);
                registered = true;

                // TASK_RUN_USE_SESSION_ID：让任务服务把进程建在指定的那个会话里。
                Invoke(task, "RunEx", null, TaskRunUseSessionId, unchecked((int)sessionId), null);
                Log.Write("已用提权任务在会话 " + sessionId + " 启动：" + executable);
                return 0;
            }
            finally
            {
                if (registered && root != null)
                {
                    try { Invoke(root, "DeleteTask", taskName, 0); }
                    catch (Exception) { /* 任务已被系统回收时删除会失败，忽略 */ }
                }
            }
        }

        /// <summary>把 "机器\用户" 和 "用户" 两种写法归一，便于比较。</summary>
        private static string Normalize(string account)
        {
            if (string.IsNullOrEmpty(account)) return "";
            int slash = account.IndexOf('\\');
            return slash >= 0 ? account.Substring(slash + 1) : account;
        }

        private static object GetProperty(object target, string name)
        {
            return target.GetType().InvokeMember(name, Get, null, target, null);
        }

        private static void SetProperty(object target, string name, object value)
        {
            target.GetType().InvokeMember(name, Set, null, target, new[] { value });
        }

        private static object Invoke(object target, string name, params object[] arguments)
        {
            return target.GetType().InvokeMember(name, Call, null, target, arguments);
        }
    }
}