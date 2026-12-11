using System;
using System.Runtime.InteropServices;

namespace AirMirror.Services;

/// <summary>
/// Volume of the Windows default playback device, through the Core Audio API
/// (no external dependency). That device receives the sound sent by the iPhone,
/// so changing this volume changes the mirror audio.
/// </summary>
public sealed class AudioOutput : IDisposable
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MmDeviceEnumerator
    {
    }

    private enum EDataFlow
    {
        Render = 0,
        Capture = 1,
        All = 2
    }

    private enum ERole
    {
        Console = 0,
        Multimedia = 1,
        Communications = 2
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IntPtr devices);
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object iface);

        int OpenPropertyStore(int access, out IntPtr store);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetState(out int state);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr notify);
        int UnregisterControlChangeNotify(IntPtr notify);
        int GetChannelCount(out uint count);
        int SetMasterVolumeLevel(float levelDb, Guid eventContext);
        int SetMasterVolumeLevelScalar(float level, Guid eventContext);
        int GetMasterVolumeLevel(out float levelDb);
        int GetMasterVolumeLevelScalar(out float level);
        int SetChannelVolumeLevel(uint channel, float levelDb, Guid eventContext);
        int SetChannelVolumeLevelScalar(uint channel, float level, Guid eventContext);
        int GetChannelVolumeLevel(uint channel, out float levelDb);
        int GetChannelVolumeLevelScalar(uint channel, out float level);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, Guid eventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    private const int ClsCtxAll = 23;

    private IAudioEndpointVolume? _volume;
    private IMMDeviceEnumerator? _enumerator;
    private string? _deviceId;

    public double Volume
    {
        get
        {
            try
            {
                return Endpoint?.GetMasterVolumeLevelScalar(out var v) == 0 ? v : 0;
            }
            catch
            {
                return 0;
            }
        }
        set
        {
            try
            {
                var clamped = (float)Math.Clamp(value, 0d, 1d);
                Endpoint?.SetMasterVolumeLevelScalar(clamped, Guid.Empty);
            }
            catch
            {
                // No audio device: do not prevent the app from running.
            }
        }
    }

    public bool Muted
    {
        get
        {
            try
            {
                return Endpoint?.GetMute(out var muted) == 0 && muted;
            }
            catch
            {
                return false;
            }
        }
        set
        {
            try
            {
                Endpoint?.SetMute(value, Guid.Empty);
            }
            catch
            {
            }
        }
    }

    public bool IsAvailable
    {
        get
        {
            try
            {
                Endpoint?.GetChannelCount(out var count);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private IAudioEndpointVolume? Endpoint
    {
        get
        {
            try
            {
                // The enumerator is created once: the volume is polled every two
                // seconds, and a fresh CoCreate per poll was pure COM churn.
                _enumerator ??= (IMMDeviceEnumerator)new MmDeviceEnumerator();

                var hr = _enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Console, out var device);
                if (hr != 0 || device is null)
                {
                    return null;
                }

                try
                {
                    // The default device can change during a session (headset plugged in
                    // to listen to the iPhone): track its identifier instead of keeping
                    // the first one found forever.
                    device.GetId(out var deviceId);
                    if (_volume is not null && deviceId == _deviceId)
                    {
                        return _volume;
                    }

                    var iid = typeof(IAudioEndpointVolume).GUID;
                    hr = device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var iface);
                    if (hr != 0)
                    {
                        return null;
                    }

                    if (_volume is not null)
                    {
                        Marshal.ReleaseComObject(_volume);
                        _volume = null;
                    }

                    _volume = (IAudioEndpointVolume)iface;
                    _deviceId = deviceId;
                    return _volume;
                }
                finally
                {
                    // The device is only used to reach the volume interface; without
                    // this release every poll leaked one COM object.
                    Marshal.ReleaseComObject(device);
                }
            }
            catch
            {
                return null;
            }
        }
    }

    public void Dispose()
    {
        if (_volume is not null)
        {
            Marshal.ReleaseComObject(_volume);
            _volume = null;
        }

        if (_enumerator is not null)
        {
            Marshal.ReleaseComObject(_enumerator);
            _enumerator = null;
        }
    }
}
