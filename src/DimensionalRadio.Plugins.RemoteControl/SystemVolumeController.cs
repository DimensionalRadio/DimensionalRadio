using System.Runtime.InteropServices;

namespace DimensionalRadio.Plugins.RemoteControl;

/// <summary>
/// 通过 Windows Core Audio COM 读写主输出设备音量与静音状态，避免外接第三方音频库。
/// 每次操作即时获取默认渲染端点，系统切换声卡或蓝牙耳机后也能自动跟上。
/// </summary>
internal static class SystemVolumeController
{
    public static (float Level, bool Muted) GetVolume()
    {
        try
        {
            return WithEndpoint(endpoint =>
            {
                Marshal.ThrowExceptionForHR(endpoint.GetMasterVolumeLevelScalar(out var level));
                Marshal.ThrowExceptionForHR(endpoint.GetMute(out var muted));
                return (Math.Clamp(level, 0f, 1f), muted);
            });
        }
        catch
        {
            return (0.5f, false);
        }
    }

    public static void SetVolume(float level)
    {
        var clamped = Math.Clamp(level, 0f, 1f);
        try
        {
            WithEndpoint(endpoint =>
            {
                var ctx = Guid.Empty;
                Marshal.ThrowExceptionForHR(endpoint.SetMasterVolumeLevelScalar(clamped, ref ctx));
                return 0;
            });
        }
        catch
        {
            // 个别虚拟音频设备在切换瞬间会返回瞬态错误，忽略即可。
        }
    }

    public static void SetMuted(bool muted)
    {
        try
        {
            WithEndpoint(endpoint =>
            {
                var ctx = Guid.Empty;
                Marshal.ThrowExceptionForHR(endpoint.SetMute(muted, ref ctx));
                return 0;
            });
        }
        catch
        {
            // 同上。
        }
    }

    private static T WithEndpoint<T>(Func<IAudioEndpointVolume, T> action)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioEndpointVolume? endpoint = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)(object)new MMDeviceEnumeratorCom();
            Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(0, 1, out device));
            var iid = typeof(IAudioEndpointVolume).GUID;
            Marshal.ThrowExceptionForHR(device.Activate(ref iid, 0x17, IntPtr.Zero, out var obj));
            endpoint = (IAudioEndpointVolume)obj;
            return action(endpoint);
        }
        finally
        {
            if (endpoint is not null) Marshal.ReleaseComObject(endpoint);
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private sealed class MMDeviceEnumeratorCom;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object interfacePtr);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
    }
}
