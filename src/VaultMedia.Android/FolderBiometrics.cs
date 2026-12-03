using Android.App;
using Android.Content;
using Android.Hardware.Fingerprints;
using Android.OS;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using System.Security.Cryptography;
using System.Text;
using Path = System.IO.Path;

namespace VaultMedia.AndroidClient;

internal sealed class FolderBiometrics(Activity activity, string scope)
{
    private readonly string _alias = "vaultmedia.folder." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    private string Blob => Path.Combine(activity.NoBackupFilesDir!.AbsolutePath, _alias);
    public bool IsBound => File.Exists(Blob);
    public bool HasSensor => activity.PackageManager?.HasSystemFeature("android.hardware.fingerprint") == true;

    // FingerprintManager selects the fingerprint sensor specifically, including on multimodal devices.
#pragma warning disable CA1422
    public bool HasEnrolledFingerprint => HasSensor &&
        (activity.GetSystemService(Context.FingerprintService) as FingerprintManager)?.HasEnrolledFingerprints == true;

    public void Forget()
    {
        using var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        if (store.ContainsAlias(_alias)) store.DeleteEntry(_alias);
        File.Delete(Blob);
    }

    public async Task Bind(char[] password, CancellationToken token)
    {
        if (!HasEnrolledFingerprint) throw new IOException("请先在系统设置中录入指纹。");
        using var generator = KeyGenerator.GetInstance("AES", "AndroidKeyStore")!;
        using var builder = new KeyGenParameterSpec.Builder(_alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
        builder.SetBlockModes("GCM")!.SetEncryptionPaddings("NoPadding")!.SetUserAuthenticationRequired(true)!
            .SetInvalidatedByBiometricEnrollment(true);
        // Older versions use per-operation biometric authentication by default.
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            builder.SetUserAuthenticationParameters(0, (int)KeyPropertiesAuthType.BiometricStrong);
        using var spec = builder.Build()!;
        generator.Init(spec);
        using var key = generator.GenerateKey()!;
        await SavePassword(key, password, token);
    }

    private async Task SavePassword(IKey key, char[] password, CancellationToken token)
    {
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        cipher.Init(Javax.Crypto.CipherMode.EncryptMode, key);
        var authorized = await Authorize(cipher, token);
        token.ThrowIfCancellationRequested();
        var plain = Encoding.UTF8.GetBytes(password);
        try
        {
            var iv = authorized.GetIV()!;
            if (iv.Length != 12) throw new IOException("设备返回了不支持的加密参数。");
            var encrypted = authorized.DoFinal(plain)!;
            File.WriteAllBytes(Blob + ".tmp", [.. iv, .. encrypted]);
            token.ThrowIfCancellationRequested();
            File.Move(Blob + ".tmp", Blob, true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); File.Delete(Blob + ".tmp"); }
    }

    public async Task<char[]> Read(CancellationToken token)
    {
        byte[] blob = File.ReadAllBytes(Blob);
        if (blob.Length <= 28) throw new IOException("请从 .dxkey 恢复指纹绑定。");
        using var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        using var key = store.GetKey(_alias, null) ?? throw new IOException("本机绑定已失效，请从 .dxkey 恢复。");
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        using var gcm = new GCMParameterSpec(128, blob[..12]);
        cipher.Init(Javax.Crypto.CipherMode.DecryptMode, key, gcm);
        var authorized = await Authorize(cipher, token);
        token.ThrowIfCancellationRequested();
        var plain = authorized.DoFinal(blob, 12, blob.Length - 12)!;
        try { return Encoding.UTF8.GetChars(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private async Task<Cipher> Authorize(Cipher cipher, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var manager = activity.GetSystemService(Context.FingerprintService) as FingerprintManager;
        if (manager?.HasEnrolledFingerprints != true) throw new IOException("请先在系统设置中录入指纹。");

        var done = new TaskCompletionSource<Cipher>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var signal = new CancellationSignal();
        void Cancel()
        {
            if (done.TrySetCanceled(token)) signal.Cancel();
        }
        using var registration = token.Register(Cancel);
        // Show, focus and dismiss notifications may still be queued after Dismiss returns.
        // Keep the Java dialog peer available to those callbacks.
        var dialog = new AlertDialog.Builder(activity)!.SetTitle("验证指纹")!.SetMessage("请触摸手机的指纹传感器。")!
            .SetNegativeButton("取消", (_, _) => Cancel())!.CreateSecure();
        dialog.SetCancelable(false);
        var callback = new LegacyResult(done);
        using var crypto = new FingerprintManager.CryptoObject(cipher);
        try
        {
            token.ThrowIfCancellationRequested();
            dialog.Show();
            manager.Authenticate(crypto, signal, 0, callback, null);
            return await done.Task;
        }
        finally
        {
            done.TrySetCanceled(token);
            if (!activity.IsDestroyed && dialog.IsShowing) dialog.Dismiss();
        }
    }
    private sealed class LegacyResult(TaskCompletionSource<Cipher> done) : FingerprintManager.AuthenticationCallback
    {
        public override void OnAuthenticationSucceeded(FingerprintManager.AuthenticationResult? result)
        {
            if (done.Task.IsCompleted) return;
            try
            {
                if (result?.CryptoObject?.Cipher is { } cipher) done.TrySetResult(cipher);
                else done.TrySetException(new IOException("系统未授权解密。"));
            }
            catch (Exception error) { done.TrySetException(error); }
        }

        public override void OnAuthenticationError(FingerprintState errorCode, Java.Lang.ICharSequence? errString)
        {
            if (!done.Task.IsCompleted) done.TrySetException(new IOException($"指纹验证未完成（{errorCode}）。"));
        }
    }
}
#pragma warning restore CA1422
