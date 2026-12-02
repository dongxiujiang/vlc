using Android.App;
using Android.Content;
using Android.Hardware.Biometrics;
using Android.Hardware.Fingerprints;
using Android.OS;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using System.Runtime.Versioning;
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

    public bool HasEnrolledFingerprint
    {
        get
        {
            if (!HasSensor) return false;
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var manager = activity.GetSystemService(Context.BiometricService) as BiometricManager;
                return manager?.CanAuthenticate((int)BiometricManagerAuthenticators.BiometricStrong) == BiometricCode.Success;
            }
            // API 28 has a biometric prompt but no BiometricManager enrollment query.
#pragma warning disable CA1422
            return (activity.GetSystemService(Context.FingerprintService) as FingerprintManager)?.HasEnrolledFingerprints == true;
#pragma warning restore CA1422
        }
    }

    public void Forget()
    {
        using var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        if (store.ContainsAlias(_alias)) store.DeleteEntry(_alias);
        File.Delete(Blob);
    }

    public async Task Bind(char[] password, CancellationToken token)
    {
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

    public async Task ReplacePassword(char[] password, CancellationToken token)
    {
        using var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        using var key = store.GetKey(_alias, null) ?? throw new IOException("指纹绑定已失效。");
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
        if (blob.Length <= 28) throw new IOException("请使用文件密码重新绑定指纹。");
        using var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        using var key = store.GetKey(_alias, null) ?? throw new IOException("本机绑定已失效，请移除绑定后重新设置。");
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
        var done = new TaskCompletionSource<Cipher>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var signal = new CancellationSignal();
        using var registration = token.Register(() => { signal.Cancel(); done.TrySetCanceled(token); });
        if (OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            var executor = activity.MainExecutor!;
            var cancel = new CancelClick(done);
            using var builder = new BiometricPrompt.Builder(activity);
            builder.SetTitle("VaultMedia 指纹验证")!.SetSubtitle("请验证本机指纹以使用绑定的文件密码")!
                .SetNegativeButton("取消", executor, cancel);
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
                builder.SetAllowedAuthenticators((int)BiometricManagerAuthenticators.BiometricStrong);
            using var prompt = builder.Build()!;
            using var crypto = new BiometricPrompt.CryptoObject(cipher);
            // Android can deliver a final callback after local cancellation completes the task.
            // Let the runtime retain the Java peers for as long as the system references them.
            var callback = new PromptResult(done);
            prompt.Authenticate(crypto, signal, executor, callback);
            return await done.Task;
        }
        else
        {
            var manager = activity.GetSystemService(Context.FingerprintService) as FingerprintManager;
            if (manager?.HasEnrolledFingerprints != true) throw new IOException("请先在系统设置中录入指纹。");
            using var dialog = new AlertDialog.Builder(activity)!.SetTitle("验证指纹")!.SetMessage("请触摸手机的指纹传感器。")!
                .SetNegativeButton("取消", (_, _) => { signal.Cancel(); done.TrySetCanceled(); })!.CreateSecure();
            dialog.SetCancelable(false); dialog.Show();
            using var crypto = new FingerprintManager.CryptoObject(cipher);
            var callback = new LegacyResult(done);
            try { manager.Authenticate(crypto, signal, 0, callback, null); return await done.Task; }
            finally { dialog.Dismiss(); }
        }
    }
    private sealed class CancelClick(TaskCompletionSource<Cipher> done) : Java.Lang.Object, IDialogInterfaceOnClickListener
    {
        public void OnClick(IDialogInterface? dialog, int which) => done.TrySetCanceled();
    }
    [SupportedOSPlatform("android28.0")]
    private sealed class PromptResult(TaskCompletionSource<Cipher> done) : BiometricPrompt.AuthenticationCallback
    {
        public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult? result)
        {
            if (result?.CryptoObject?.Cipher is { } cipher) done.TrySetResult(cipher);
            else done.TrySetException(new IOException("系统未授权解密。"));
        }
        public override void OnAuthenticationError(BiometricErrorCode errorCode, Java.Lang.ICharSequence? errString)
            => done.TrySetException(new IOException(errString?.ToString() ?? "生物识别未完成。"));
    }
    [UnsupportedOSPlatform("android28.0")]
    private sealed class LegacyResult(TaskCompletionSource<Cipher> done) : FingerprintManager.AuthenticationCallback
    {
        public override void OnAuthenticationSucceeded(FingerprintManager.AuthenticationResult? result)
        {
            if (result?.CryptoObject?.Cipher is { } cipher) done.TrySetResult(cipher);
            else done.TrySetException(new IOException("系统未授权解密。"));
        }
        public override void OnAuthenticationError(FingerprintState errorCode, Java.Lang.ICharSequence? errString)
            => done.TrySetException(new IOException(errString?.ToString() ?? "指纹验证未完成。"));
    }
}
