using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Cove.Core.Contracts;

namespace Cove.Win32.Audio;

/// <summary>
/// Enumerates active Windows 11 audio playback devices via NAudio WASAPI and switches the
/// system default output device across Console, Multimedia, and Communications roles via IPolicyConfig.
/// </summary>
public sealed class AudioOutputDeviceService : IAudioOutputDeviceService
{
    private readonly IShellLogger _logger;

    public AudioOutputDeviceService(IShellLogger logger)
    {
        _logger = logger;
    }

    public IReadOnlyList<AudioOutputDeviceInfo> GetOutputDevices()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId = def?.ID;
            }
            catch { }

            var list = new List<AudioOutputDeviceInfo>();
            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (dev)
                {
                    list.Add(new AudioOutputDeviceInfo(
                        dev.ID,
                        dev.FriendlyName,
                        string.Equals(dev.ID, defaultId, StringComparison.OrdinalIgnoreCase)));
                }
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(AudioOutputDeviceService), $"Failed enumerating audio outputs: {ex.Message}");
            return Array.Empty<AudioOutputDeviceInfo>();
        }
    }

    public bool SetDefaultOutputDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;

        IPolicyConfig? policy = null;
        try
        {
            policy = (IPolicyConfig)new CPolicyConfigClient();
            policy.SetDefaultEndpoint(deviceId, ERole.EConsole);
            policy.SetDefaultEndpoint(deviceId, ERole.EMultimedia);
            policy.SetDefaultEndpoint(deviceId, ERole.ECommunications);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(AudioOutputDeviceService), $"Failed switching audio output: {ex.Message}");
            return false;
        }
        finally
        {
            if (policy is not null && Marshal.IsComObject(policy))
                Marshal.ReleaseComObject(policy);
        }
    }

    private enum ERole
    {
        EConsole = 0,
        EMultimedia = 1,
        ECommunications = 2
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class CPolicyConfigClient { }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string pszDeviceName, nint ppFormat);
        [PreserveSig] int GetDeviceFormat(string pszDeviceName, bool bDefault, nint ppFormat);
        [PreserveSig] int ResetDeviceFormat(string pszDeviceName);
        [PreserveSig] int SetDeviceFormat(string pszDeviceName, nint pEndpointFormat, nint mixFormat);
        [PreserveSig] int GetProcessingPeriod(string pszDeviceName, bool bDefault, nint pmftDefaultPeriod, nint pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod(string pszDeviceName, nint pmftPeriod);
        [PreserveSig] int GetShareMode(string pszDeviceName, nint pMode);
        [PreserveSig] int SetShareMode(string pszDeviceName, nint mode);
        [PreserveSig] int GetPropertyValue(string pszDeviceName, nint key, nint pv);
        [PreserveSig] int SetPropertyValue(string pszDeviceName, nint key, nint pv);
        [PreserveSig] int SetDefaultEndpoint([In, MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, [In, MarshalAs(UnmanagedType.U4)] ERole role);
        [PreserveSig] int SetEndpointVisibility(string pszDeviceName, bool bVisible);
    }
}
