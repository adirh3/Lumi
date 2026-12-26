using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lumi.Remote.Protocol;

/// <summary>
/// A phone without a valid connect grant can't reach even /hello. Its browser can, after Microsoft
/// sign-in. The browser carries a short-lived proof and an opaque reply, never the saved pairing or
/// the connect grant. Both ends already share a random 256-bit secret: the QR invitation or pairing.
/// </summary>
public static class RemoteTunnelSignIn
{
    public const string ProofHeader = "X-Lumi-Tunnel-Proof";
    public const string AuthorizationHeader = "X-Tunnel-Authorization";
    private const int ChallengeBytes = 24;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    // The CLI may advertise a service-assigned web alias, not the management tunnel ID.
    public static bool IsOrigin(string origin)
    {
        var match = Regex.Match(origin, @"\Ahttps://[a-z0-9][a-z0-9-]{0,60}-([0-9]{1,5})\.[a-z0-9]{1,63}\.devtunnels\.ms\z");
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            && port is >= 1 and <= 65535;
    }

    public static string CreateProof(string origin, string secret, DateTimeOffset now)
    {
        var challenge = RandomNumberGenerator.GetBytes(ChallengeBytes);
        BinaryPrimitives.WriteInt64BigEndian(challenge, now.ToUnixTimeSeconds());
        var id = Convert.ToHexString(challenge);
        return id + Convert.ToHexString(Proof(origin, secret, id));
    }

    public static bool Matches(string origin, string? secret, string? proof, DateTimeOffset now)
    {
        if (!RemoteProtocol.IsPairingTicket(secret) || proof is not { Length: (ChallengeBytes + 32) * 2 }
            || !proof.All(char.IsAsciiHexDigit))
            return false;
        var bytes = Convert.FromHexString(proof);
        var issued = BinaryPrimitives.ReadInt64BigEndian(bytes);
        var seconds = now.ToUnixTimeSeconds();
        return issued >= seconds - RemoteProtocol.PairingCodeLifetime.TotalSeconds && issued <= seconds + 60
            && CryptographicOperations.FixedTimeEquals(bytes.AsSpan(ChallengeBytes),
                Proof(origin, secret!, proof[..(ChallengeBytes * 2)]));
    }

    private static byte[] Proof(string origin, string secret, string challenge) =>
        HMACSHA256.HashData(Convert.FromHexString(secret), Encoding.UTF8.GetBytes($"Lumi Android sign-in\n{origin}\n{challenge}"));

    private static AesGcm ReplyCipher(string secret, string proof) =>
        new(HKDF.DeriveKey(HashAlgorithmName.SHA256, Convert.FromHexString(secret), 32,
            Convert.FromHexString(proof), "Lumi Android connect grant"u8.ToArray()), TagBytes);

    public static string Protect(RemoteTunnelAccess access, string secret, string proof)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(access, RemoteJsonContext.Default.RemoteTunnelAccess);
        var envelope = new byte[NonceBytes + TagBytes + plain.Length];
        var nonce = envelope.AsSpan(0, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var cipher = ReplyCipher(secret, proof);
        cipher.Encrypt(nonce, plain, envelope.AsSpan(NonceBytes + TagBytes), envelope.AsSpan(NonceBytes, TagBytes));
        return Convert.ToBase64String(envelope);
    }

    public static RemoteTunnelAccess Open(string reply, string secret, string proof)
    {
        if (reply.Length > 16 * 1024)
            throw new InvalidDataException();
        var envelope = Convert.FromBase64String(reply);
        if (envelope.Length <= NonceBytes + TagBytes)
            throw new InvalidDataException();
        var plain = new byte[envelope.Length - NonceBytes - TagBytes];
        using var cipher = ReplyCipher(secret, proof);
        cipher.Decrypt(envelope.AsSpan(0, NonceBytes), envelope.AsSpan(NonceBytes + TagBytes),
            envelope.AsSpan(NonceBytes, TagBytes), plain);
        return JsonSerializer.Deserialize(plain, RemoteJsonContext.Default.RemoteTunnelAccess)
            ?? throw new InvalidDataException();
    }
}
