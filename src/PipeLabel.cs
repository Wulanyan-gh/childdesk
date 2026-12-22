using System;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CDesk
{
    /// <summary>
    /// 给命名管道写入"中等完整性"标签。
    ///
    /// 为什么需要：守护进程以管理员权限运行（高完整性），命令行往往是普通权限（中等）。
    /// 管道对象由高完整性进程创建时，默认会带上高完整性标签，而 Windows 的
    /// "禁止向上写"规则会把普通权限的客户端直接挡在门外——表现就是
    /// `Connect()` 抛 UnauthorizedAccessException（"对路径的访问被拒绝"）。
    ///
    /// 显式把标签设为中等后，同机同用户（以及同级/更低权限的进程）都能连上来；
    /// 访问控制在 DACL 里仍然由"本用户 + 已认证用户"控制，网络侧依旧拒绝。
    /// </summary>
    internal static class PipeLabel
    {
        private const uint SddlRevision1 = 1;
        private const int SeKernelObject = 6;
        private const uint LabelSecurityInformation = 0x10;

        // ML = 强制标签 ACE，NW = 禁止向上写，LW = 低完整性 SID (S-1-16-4096)。
        //
        // 为什么用 Low 而不是 Medium：实测（180，12-22）把标签设成 Medium 后，
        // 普通权限（Medium）的客户端**写管道仍然被拒**（CreateFile 0x1 读行、0x2 写不行），
        // 所以 Medium 标签并不能让普通终端连上；设成 Low 后 Medium 客户端可以正常读写。
        // 访问控制仍由 DACL 把关（只放本用户 + Authenticated Users + INTERACTIVE，网络拒绝）。
        private const string MediumLabelSddl = "S:(ML;;NW;;;LW)";

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
            string stringSecurityDescriptor, uint stringSdRevision, out IntPtr securityDescriptor, IntPtr securityDescriptorSize);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSecurityDescriptorSacl(
            IntPtr securityDescriptor, [MarshalAs(UnmanagedType.Bool)] out bool saclPresent,
            out IntPtr sacl, [MarshalAs(UnmanagedType.Bool)] out bool saclDefaulted);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern uint SetSecurityInfo(
            SafeHandle handle, int objectType, uint securityInformation,
            IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        /// <summary>把管道标签降到中等完整性；失败只记日志，不影响管道本身可用性。</summary>
        internal static void RelaxToMedium(NamedPipeServerStream pipe)
        {
            IntPtr descriptor = IntPtr.Zero;
            try
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptor(MediumLabelSddl, SddlRevision1, out descriptor, IntPtr.Zero))
                {
                    Log.Write("管道标签：构造安全描述符失败（" + new Win32Exception(Marshal.GetLastWin32Error()).Message + "）");
                    return;
                }

                bool present;
                bool defaulted;
                IntPtr sacl;
                if (!GetSecurityDescriptorSacl(descriptor, out present, out sacl, out defaulted) || !present)
                {
                    Log.Write("管道标签：没有取到 SACL");
                    return;
                }

                uint result = SetSecurityInfo(pipe.SafePipeHandle, SeKernelObject, LabelSecurityInformation,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, sacl);
                if (result != 0)
                {
                    Log.Write("管道标签：设置失败（Win32 " + result + "：" + new Win32Exception((int)result).Message + "）");
                }
            }
            catch (Exception ex)
            {
                Log.Write("管道标签：异常 " + ex.Message);
            }
            finally
            {
                if (descriptor != IntPtr.Zero) LocalFree(descriptor);
            }
        }
    }
}