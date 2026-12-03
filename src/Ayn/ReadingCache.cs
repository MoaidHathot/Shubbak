using Ayn.Core;

namespace Ayn;

[Flags]
internal enum ReadingParts
{
    None = 0, Camera = 1, Microphone = 2, Screen = 4, Audio = 8, Power = 16, Theme = 32,
    All = Camera | Microphone | Screen | Audio | Power | Theme,
}

/// <summary>Owned by the watcher loop. Each OS notification identifies which fields can have changed.</summary>
internal sealed class ReadingCache(IConsentStore store,
    Func<(bool? MicMuted, bool? SpeakerMuted, string? Mic, string? Speaker)> readAudio,
    Func<PowerReading?> readPower, Func<bool?> readTheme)
{
    private Reading _last = Reading.Idle;

    public Reading Read(ReadingParts parts)
    {
        var (micMuted, speakerMuted, mic, speaker) = (parts & ReadingParts.Audio) != 0 ? readAudio()
            : (_last.MicrophoneMuted, _last.SpeakerMuted, _last.MicrophoneDeviceName, _last.SpeakerDeviceName);
        return _last = new Reading(
            (parts & ReadingParts.Camera) != 0 ? Reading.ReadApps(store, DeviceKind.Camera) : _last.CameraApps,
            (parts & ReadingParts.Microphone) != 0 ? Reading.ReadApps(store, DeviceKind.Microphone) : _last.MicrophoneApps,
            micMuted,
            (parts & ReadingParts.Screen) != 0 ? Reading.ReadApps(store, DeviceKind.Screen) : _last.ScreenApps,
            speakerMuted, (parts & ReadingParts.Power) != 0 ? readPower() : _last.Power,
            (parts & ReadingParts.Theme) != 0 ? readTheme() : _last.DarkTheme, speaker, mic);
    }
}
