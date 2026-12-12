using System.Text.Json.Serialization;

namespace Lumi.Remote.Protocol;

/// <summary>
/// Dictation from a phone: the phone records and streams its audio to the PC while the user speaks
/// (<see cref="RemoteProtocol.Routes.Voice"/>), and the PC turns it into text with its own on-device speech model.
/// </summary>
public static class RemoteVoice
{
    /// <summary>Audio is 16-bit little-endian PCM, mono, at this rate: what the PC's speech model hears.</summary>
    public const int SampleRate = 16000;

    public const int BytesPerSecond = SampleRate * 2;

    /// <summary>The most audio one request may carry. A phone sends what it heard every half second or so.</summary>
    public const int MaxChunkBytes = 512 * 1024;

    /// <summary>The longest dictation, after which the phone finishes it by itself.</summary>
    public const int MaxSeconds = 10 * 60;

    public const long MaxBytes = (long)MaxSeconds * BytesPerSecond;

    /// <summary>The PC forgets a dictation that sent nothing for this long, and the phone starts it again.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Query parameters of <see cref="RemoteProtocol.Routes.Voice"/>.</summary>
    public static class Query
    {
        /// <summary>The dictation, a GUID the phone makes when it starts recording.</summary>
        public const string Session = "session";

        /// <summary>This piece's place in the dictation, from 0; a piece sent again keeps its number.</summary>
        public const string Sequence = "seq";

        /// <summary><c>1</c> on the last piece: the PC answers it with the words heard.</summary>
        public const string Final = "final";

        /// <summary><c>1</c> to throw the dictation away.</summary>
        public const string Cancel = "cancel";
    }

    /// <summary>Values of <see cref="RemoteVoiceState.State"/>.</summary>
    public static class States
    {
        public const string Ready = "ready";

        /// <summary>The speech model isn't on the PC yet; <see cref="RemoteProtocol.Actions.InstallVoice"/> downloads it.</summary>
        public const string NeedsModel = "needs-model";

        public const string Downloading = "downloading";

        /// <summary>This PC can't run the speech model.</summary>
        public const string Unavailable = "unavailable";
    }

    /// <summary>Values of <see cref="RemoteVoiceResult.Error"/>, which the phone puts in its own words.</summary>
    public static class Errors
    {
        /// <summary>The speech model is missing or damaged; <see cref="RemoteVoiceResult.Voice"/> says what setting it up takes.</summary>
        public const string NeedsModel = "needs-model";

        /// <summary>Sound arrived, but no words were recognized.</summary>
        public const string NoSpeech = "no-speech";

        /// <summary>Only digital silence arrived: the phone's microphone is muted or blocked.</summary>
        public const string Silent = "silent";

        /// <summary>The PC doesn't know this dictation (it went quiet too long, or the PC restarted): send it again from the start.</summary>
        public const string Expired = "expired";

        /// <summary>Other phones are dictating to this PC right now.</summary>
        public const string Busy = "busy";

        /// <summary>The dictation passed <see cref="MaxSeconds"/>.</summary>
        public const string TooLong = "too-long";

        public const string Unavailable = "unavailable";

        /// <summary>Transcription failed; <see cref="RemoteVoiceResult.Message"/> says why.</summary>
        public const string Failed = "failed";
    }
}

/// <summary>Whether the PC can turn a phone's voice into text now (<see cref="RemoteProtocol.Actions.VoiceStatus"/>).</summary>
public sealed class RemoteVoiceState
{
    /// <summary>One of <see cref="RemoteVoice.States"/>.</summary>
    public string State { get; set; } = RemoteVoice.States.Unavailable;

    /// <summary>The size of the speech model's one-time download, in bytes.</summary>
    public long DownloadBytes { get; set; }

    /// <summary>How much of the download has arrived.</summary>
    public long ReceivedBytes { get; set; }

    /// <summary>The last download stopped without finishing; the PC has nothing half-saved.</summary>
    public bool DownloadFailed { get; set; }
}

/// <summary>The PC's answer to a piece of dictated audio (<see cref="RemoteProtocol.Routes.Voice"/>).</summary>
public sealed class RemoteVoiceResult
{
    public bool Ok { get; set; }

    /// <summary>On the last piece: the words heard, as they go into the composer.</summary>
    public string? Text { get; set; }

    /// <summary>One of <see cref="RemoteVoice.Errors"/>, or null.</summary>
    public string? Error { get; set; }

    /// <summary>Why transcription failed, for <see cref="RemoteVoice.Errors.Failed"/>.</summary>
    public string? Message { get; set; }

    /// <summary>With <see cref="RemoteVoice.Errors.NeedsModel"/>: what setting voice typing up takes.</summary>
    public RemoteVoiceState? Voice { get; set; }

    /// <summary>Client-only: the PC didn't answer (no connection, or the request timed out); the piece can be sent again.</summary>
    [JsonIgnore]
    public bool IsUnreachable { get; set; }
}
