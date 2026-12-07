using NAudio.CoreAudioApi;

namespace SoundPal.Core;

/// <summary>One audio endpoint as seen by the app.</summary>
public sealed record AudioDevice(string Id, string Name, bool IsDefault, DataFlow Flow)
{
    public override string ToString() => (IsDefault ? "★ " : "   ") + Name;
}

/// <summary>Enumerates playback / recording endpoints.</summary>
public static class AudioDevices
{
    public static IReadOnlyList<AudioDevice> Render() => Enumerate(DataFlow.Render);

    /// <summary>这台机器上有没有装 VB-CABLE（或同类的虚拟声卡）。</summary>
    public static bool HasVirtualCable()
    {
        try
        {
            return Render().Any(d => d.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase))
                   || Capture().Any(d => d.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<AudioDevice> Capture() => Enumerate(DataFlow.Capture);

    private static IReadOnlyList<AudioDevice> Enumerate(DataFlow flow)
    {
        var result = new List<AudioDevice>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using var def = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
                defaultId = def.ID;
            }
            catch
            {
                // no default endpoint of this flow - harmless
            }

            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                try
                {
                    result.Add(new AudioDevice(device.ID, device.FriendlyName, device.ID == defaultId, flow));
                }
                finally
                {
                    device.Dispose();
                }
            }
        }
        catch
        {
            // audio service unavailable - return what we have
        }

        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        return result;
    }

    public static MMDevice Open(string deviceId)
    {
        var enumerator = new MMDeviceEnumerator();
        return enumerator.GetDevice(deviceId);
    }

    /// <summary>Find the first endpoint whose name contains <paramref name="fragment"/>.</summary>
    public static AudioDevice? Find(IEnumerable<AudioDevice> devices, string fragment)
        => devices.FirstOrDefault(d => d.Name.Contains(fragment, StringComparison.CurrentCultureIgnoreCase));
}
