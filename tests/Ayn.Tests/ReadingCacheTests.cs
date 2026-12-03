using Ayn.Core;

namespace Ayn.Tests;

public sealed class ReadingCacheTests
{
    [Fact]
    public void VolumeAndPowerNotificationsDoNotWalkTheConsentRegistry()
    {
        var store = new CountingStore();
        int audio = 0, power = 0, theme = 0;
        var cache = new ReadingCache(store,
            () => { audio++; return (false, true, "mic", "speaker"); },
            () => { power++; return new PowerReading(BatteryPercent: power); },
            () => { theme++; return false; });
        Reading initial = cache.Read(ReadingParts.All);
        Reading next = cache.Read(ReadingParts.Power | ReadingParts.Audio);
        Assert.Equal(3, store.Calls.Count);
        Assert.Equal((2, 2, 1), (audio, power, theme));
        Assert.Equal(2, next.Power?.BatteryPercent);
        Assert.Same(initial.CameraApps, next.CameraApps);
        store.Active = true;
        Reading camera = cache.Read(ReadingParts.Camera);
        Assert.Equal(["app"], camera.CameraApps);
        Assert.Equal(DeviceKind.Camera, store.Calls[3]);
        Assert.Same(next.MicrophoneApps, camera.MicrophoneApps);
        Assert.Same(next.Power, camera.Power);
        Assert.Equal(4, store.Calls.Count);
        Assert.Equal(["app"], cache.Read(ReadingParts.All).MicrophoneApps);
    }

    private sealed class CountingStore : IConsentStore
    {
        public readonly List<DeviceKind> Calls = [];
        public bool Active { get; set; }
        public IReadOnlyList<ConsentEntry> Read(DeviceKind device)
        {
            Calls.Add(device);
            return Active ? [new ConsentEntry("app", 1, 0)] : [];
        }
    }
}
