using System.Text;
using System.Text.Json;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Android;

internal sealed class AndroidTunnelPlatform(Context context) : IPhoneTunnelPlatform
{
    private const string Alias = "lumi.dev-tunnel";
    private const string KeyStoreName = "AndroidKeyStore";
    private static Pending? _pending;

    private sealed record Pending(string Origin, string Proof)
    {
        internal TaskCompletionSource<string?> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task<string?> SignInAsync(string origin, string proof, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pending = new Pending(origin, proof);
        Interlocked.Exchange(ref _pending, pending)?.Reply.TrySetResult(null);
        try
        {
            var activity = MainActivity.Current ?? throw new InvalidOperationException(Strings.Get("BrowserSignIn"));
            var url = $"{origin}/app/android-sign-in.html?request={proof}";
            if (context.PackageName == "com.lumi.mobile.preview")
                url += "&preview=1";
            using var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url));
            activity.StartActivity(intent);
            return await pending.Reply.Task.WaitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is ActivityNotFoundException or Java.Lang.SecurityException)
        {
            throw new InvalidOperationException(Strings.Get("TunnelFailed"), ex);
        }
        finally { Interlocked.CompareExchange(ref _pending, null, pending); }
    }

    // MainActivity is singleTask. Its new intent arrives before OnResume; coming back without
    // a matching reply (Back in the browser) ends the attempt. Never treat a late reply as setup.
    internal static void OnReturn(Intent intent, string origin)
    {
        var proof = intent.GetStringExtra("lumiTunnelProof");
        var reply = intent.GetStringExtra("lumiTunnelReply");
        intent.RemoveExtra("lumiTunnelProof");
        intent.RemoveExtra("lumiTunnelReply");
        if (_pending is { } pending && pending.Origin == origin && pending.Proof == proof)
            pending.Reply.TrySetResult(reply);
    }

    internal static void OnResume() => _pending?.Reply.TrySetResult(null);

    private ISharedPreferences Preferences => context.GetSharedPreferences(Alias, FileCreationMode.Private)!;

    private static IKey OpenKey()
    {
        using var store = KeyStore.GetInstance(KeyStoreName)!;
        store.Load(null);
        if (store.GetKey(Alias, null) is { } existing)
            return existing;

        using var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, KeyStoreName)!;
        using var builder = new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
        builder.SetKeySize(256);
        builder.SetBlockModes(KeyProperties.BlockModeGcm);
        builder.SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone);
        using var spec = builder.Build();
        generator.Init(spec);
        return generator.GenerateKey()!;
    }

    private static bool IsStorageError(Exception error) => error is GeneralSecurityException or ProviderException
        or Java.IO.IOException or Java.Lang.IllegalStateException or Java.Lang.IllegalArgumentException
        or FormatException or JsonException;

    public RemoteTunnelAccess? Read(string key)
    {
        if (Preferences.GetString(key, null) is not { } saved)
            return null;
        try
        {
            var bytes = Convert.FromBase64String(saved);
            if (bytes.Length <= 12 + 16)
                throw new FormatException();
            using var secret = OpenKey();
            using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
            using var parameters = new GCMParameterSpec(128, bytes[..12]);
            cipher.Init(CipherMode.DecryptMode, secret, parameters);
            cipher.UpdateAAD(Encoding.UTF8.GetBytes(key));
            var plain = cipher.DoFinal(bytes[12..])!;
            return JsonSerializer.Deserialize(plain, RemoteJsonContext.Default.RemoteTunnelAccess);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            global::Android.Util.Log.Warn("LumiTunnel", $"Could not open saved connection ({ex.GetType().Name}).");
            return null;
        }
    }

    public void Write(string key, RemoteTunnelAccess? access)
    {
        using var editor = Preferences.Edit()!;
        if (access is null)
        {
            editor.Remove(key);
            editor.Apply();
            return;
        }
        try
        {
            using var secret = OpenKey();
            using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
            cipher.Init(CipherMode.EncryptMode, secret);
            cipher.UpdateAAD(Encoding.UTF8.GetBytes(key));
            var plain = JsonSerializer.SerializeToUtf8Bytes(access, RemoteJsonContext.Default.RemoteTunnelAccess);
            var encrypted = cipher.DoFinal(plain)!;
            editor.PutString(key, Convert.ToBase64String([.. cipher.GetIV()!, .. encrypted]));
            editor.Apply();
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            // The current process can still use its grant. Never fall back to writing it in clear.
            global::Android.Util.Log.Warn("LumiTunnel", $"Could not save connection ({ex.GetType().Name}).");
        }
    }
}
