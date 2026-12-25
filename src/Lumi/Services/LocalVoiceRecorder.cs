using System.Buffers.Binary;
using System.Diagnostics;
using Lumi.Mobile.Services;

namespace Lumi.Services;

/// <summary>
/// This computer's microphone, for dictating into another computer's chat: what it hears goes there as a phone's voice
/// does, and that computer turns it into words.
/// </summary>
internal sealed class LocalVoiceRecorder : IVoiceRecorder
{
    public bool IsAvailable => VoiceInputService.IsSupportedOnThisComputer;

    /// <summary>Where the system lets an app use the microphone. Null where there is no such page.</summary>
    private static string? MicrophoneSettingsUri
        => OperatingSystem.IsWindows() ? "ms-settings:privacy-microphone"
            : OperatingSystem.IsMacOS() ? "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone"
            : null;

    public static bool HasMicrophoneSettings => MicrophoneSettingsUri is not null;

    public static void OpenMicrophoneSettings()
    {
        if (MicrophoneSettingsUri is not { } uri)
            return;
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Voice] Could not open microphone settings: {ex.Message}");
        }
    }

    public bool CanOpenSettings => HasMicrophoneSettings;

    public void OpenSettings() => OpenMicrophoneSettings();

    public Task<MicrophoneAccess> RequestAccessAsync() => Task.FromResult(MicrophoneAccess.Allowed);

    public async Task<IAsyncDisposable> StartAsync(Action<ReadOnlyMemory<byte>> onAudio, CancellationToken cancellationToken)
    {
        var microphone = new LocalVoiceInputBackend(await VoiceModelStore.RecommendedAsync());
        try
        {
            // Never on the UI thread: opening a microphone can take a while.
            await Task.Run(() => microphone.StartCaptureAsync(samples => onAudio(ToPcm(samples)), cancellationToken), cancellationToken);
            return microphone;
        }
        catch
        {
            await microphone.DisposeAsync();
            throw;
        }
    }

    /// <summary>16-bit PCM, as a phone's microphone delivers it.</summary>
    internal static byte[] ToPcm(ReadOnlySpan<float> samples)
    {
        var pcm = new byte[samples.Length * sizeof(short)];
        for (var index = 0; index < samples.Length; index++)
            BinaryPrimitives.WriteInt16LittleEndian(
                pcm.AsSpan(index * sizeof(short)), (short)(Math.Clamp(samples[index], -1f, 1f) * short.MaxValue));
        return pcm;
    }
}