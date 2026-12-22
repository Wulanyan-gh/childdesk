using System;
using System.Runtime.InteropServices;

namespace CDesk
{
    /// <summary>
    /// 把"本进程自己"的音频会话静音——用于 RDP 音频重定向时避免子会话的声音从主会话扬声器出来。
    ///
    /// 为什么不是改系统默认播放设备：那会把主会话所有程序的声音一起改掉（用户明确否决）。
    /// 这里只静音**本进程**（守护进程，也就是那个 RDP 客户端）在默认渲染端点上的会话，
    /// 主会话其他程序照常出声。思路来自 Annex v5 的 ViewerAudio.cs，
    /// 但那份代码的 IID 写错过（v6 记录"从未生效"），所以这里全部按 audiosession.h 重新声明。
    ///
    /// 注意：只有 RDP 音频重定向开着（audio.mode=stream）才有会话可静音；
    /// audio.mode=mute（不重定向）时子会话连音频端点都没有，静音与否都无声。
    /// </summary>
    internal static class AudioSessionMute
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
            [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr callback);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr callback);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
                [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetState(out int state);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            // IAudioSessionManager（基接口）的四个方法
            [PreserveSig] int GetAudioSessionControl(IntPtr audioSessionGuid, int streamFlags, out IntPtr control);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr audioSessionGuid, int streamFlags, out IntPtr volume);
            // IAudioSessionManager2 自己的方法
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator enumerator);
            [PreserveSig] int RegisterSessionNotification(IntPtr notify);
            [PreserveSig] int UnregisterSessionNotification(IntPtr notify);
            [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr notify);
            [PreserveSig] int UnregisterDuckNotification(IntPtr notify);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetSession(int index, out IAudioSessionControl session);
        }

        [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl
        {
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName(out IntPtr name);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid eventContext);
            [PreserveSig] int GetIconPath(out IntPtr path);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid eventContext);
            [PreserveSig] int GetGroupingParam(out Guid groupingId);
            [PreserveSig] int SetGroupingParam(ref Guid groupingId, ref Guid eventContext);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr notify);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notify);
        }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName(out IntPtr name);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid eventContext);
            [PreserveSig] int GetIconPath(out IntPtr path);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid eventContext);
            [PreserveSig] int GetGroupingParam(out Guid groupingId);
            [PreserveSig] int SetGroupingParam(ref Guid groupingId, ref Guid eventContext);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr notify);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notify);
            [PreserveSig] int GetSessionIdentifier(out IntPtr identifier);
            [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr instanceIdentifier);
            [PreserveSig] int GetProcessId(out uint processId);
            [PreserveSig] int IsSystemSoundsSession();
            [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
            [PreserveSig] int GetMasterVolume(out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        /// <summary>把本进程在默认渲染端点上的会话静音/取消静音。返回命中的会话数。</summary>
        internal static int SetMuteForCurrentProcess(bool mute)
        {
            int matched = 0;
            try
            {
                IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                IMMDevice device;
                if (enumerator.GetDefaultAudioEndpoint(0, 0, out device) != 0) return 0;

                Guid managerId = typeof(IAudioSessionManager2).GUID;
                object iface;
                if (device.Activate(ref managerId, 0x17, IntPtr.Zero, out iface) != 0) return 0;
                IAudioSessionManager2 manager = (IAudioSessionManager2)iface;

                IAudioSessionEnumerator sessionEnumerator;
                if (manager.GetSessionEnumerator(out sessionEnumerator) != 0) return 0;

                int count;
                if (sessionEnumerator.GetCount(out count) != 0) return 0;

                uint self = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl control;
                    if (sessionEnumerator.GetSession(i, out control) != 0 || control == null) continue;
                    IAudioSessionControl2 control2 = control as IAudioSessionControl2;
                    if (control2 == null) continue;

                    uint pid;
                    if (control2.GetProcessId(out pid) != 0) continue;
                    if (pid != self) continue;

                    ISimpleAudioVolume volume = control as ISimpleAudioVolume;
                    if (volume == null) continue;
                    Guid context = Guid.Empty;
                    if (volume.SetMute(mute, ref context) == 0) matched++;
                }
            }
            catch (Exception ex)
            {
                Log.Write("音频会话静音失败：" + ex.Message);
            }
            return matched;
        }
    }
}