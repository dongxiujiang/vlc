using Android.App;
using Android.Content;
using System.Security.Cryptography;
using Android.Views;
using Android.Widget;
using Android.Security.Keystore;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private FolderBiometrics DeviceBinding => new(this, "device-default-v1");
    private ISharedPreferences BiometricSettings => GetSharedPreferences("fingerprint-options", FileCreationMode.Private)!;
    private FolderBiometrics? ActiveBinding => BiometricSettings.GetBoolean("enabled", true) ? StoredBinding : null;
    private FolderBiometrics? StoredBinding
    {
        get
        {
            var device = DeviceBinding;
            if (device.IsBound) return device;
            if (BiometricSettings.GetBoolean("ignore-folder-bindings", false)) return null;
            var folder = new FolderBiometrics(this, _preferences.LastFolder ?? "local");
            return folder.IsBound ? folder : null;
        }
    }

    private void StartFingerprintFlow()
    {
        if (ActiveBinding is not null)
        {
            if (_vaultMode && VaultTree is not null) { _promptOnReturn = true; PromptAfterReturn(); }
        }
        else if (!BiometricSettings.GetBoolean("direct-setup-seen", false)) FingerprintOptions(true);
    }

    private void ShowPasswordEntry()
    {
        if (_destroyed) return;
        _passwordRow.Visibility = ViewStates.Visible;
        _passwordBox.RequestFocus();
        _status.Text = "输入对应文件的密码，然后点解锁。";
    }

    private void FingerprintOptions(bool firstRun)
    {
        if (_operation is not null || _destroyed) return;
        var binding = ActiveBinding;
        var panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        panel.SetPadding(Dp(24), Dp(12), Dp(24), 0);
        var toggle = new Switch(this) { Text = "绑定指纹", Checked = binding is not null };
        panel.AddView(toggle);
        var ready = DeviceBinding.HasEnrolledFingerprint;
        panel.AddView(Label(binding is not null ? "已绑定。加密和解锁优先验证指纹，也可使用文件密码。"
            : ready ? "打开开关并按指纹即可建立本次绑定。请保存恢复密码，卸载或换手机后需要用它打开本次指纹加密的文件。"
            : "当前没有可用的系统指纹。可直接使用文件密码，录入系统指纹后再开启。", 14, Muted));
        toggle.Enabled = ready || binding is not null;
        Android.Widget.Button? recovery = null;
        if (binding is not null)
        {
            recovery = new Android.Widget.Button(this) { Text = "查看恢复密码" };
            panel.AddView(recovery);
        }
        var dialog = new AlertDialog.Builder(this)!.SetTitle(firstRun ? "首次使用 · 指纹绑定" : "指纹与文件密码")!
            .SetView(panel)!.SetNegativeButton(firstRun ? "暂用密码" : "关闭", (_, _) => { })!
            .SetPositiveButton("使用文件密码", (_, _) => ShowPasswordEntry())!.CreateSecure();
        dialog.DismissEvent += (_, _) => BiometricSettings.Edit()!.PutBoolean("direct-setup-seen", true)!.Apply();
        if (recovery is not null && binding is not null)
            recovery.Click += async (_, _) => { dialog.Dismiss(); await ShowRecoveryPassword(binding); };
        toggle.CheckedChange += (_, e) =>
        {
            dialog.Dismiss();
            if (e.IsChecked) _ = EnableFingerprint();
            else if (binding is not null)
                new AlertDialog.Builder(this)!.SetTitle("关闭指纹优先？")!
                    .SetMessage("关闭后将使用密码。指纹加密的文件可用恢复密码打开，也可在本机重新开启指纹。")!
                    .SetNegativeButton("取消", (_, _) => { })!
                    .SetPositiveButton("关闭绑定", async (_, _) =>
                    {
                        BiometricSettings.Edit()!.PutBoolean("enabled", false)!.Apply();
                        using var op = new CancellationTokenSource(); _operation = op;
                        try { await ClearUnlock(); if (!_destroyed) ShowPasswordEntry(); }
                        catch (Exception error) { if (!_destroyed) Error(error); }
                        finally { _operation = null; }
                    })!.ShowSecure();
        };
        dialog.Show();
    }

    private async Task EnableFingerprint()
    {
        if (_operation is not null) return;
        using var op = new CancellationTokenSource(); _operation = _biometricOperation = op;
        char[] secret = [];
        try
        {
            if (StoredBinding is { } existing)
                secret = await existing.Read(op.Token);
            else
            {
                byte[] random = RandomNumberGenerator.GetBytes(16);
                try { secret = new char[22]; System.Buffers.Text.Base64Url.EncodeToChars(random, secret); }
                finally { CryptographicOperations.ZeroMemory(random); }
                await DeviceBinding.Bind(secret, op.Token);
            }
            BiometricSettings.Edit()!.PutBoolean("enabled", true)!.Apply();
            if (!_destroyed) _status.Text = "指纹已绑定。请点右上角锁图标查看并保存恢复密码，以便卸载或换机后使用。";
        }
        catch (KeyPermanentlyInvalidatedException) { if (!_destroyed && StoredBinding is { } old) OfferReset(old); }
        catch (Exception) { if (!_destroyed) _status.Text = "指纹绑定未完成，可继续使用文件密码。"; }
        finally { Array.Clear(secret); _biometricOperation = null; _operation = null; }
    }

    private async Task ShowRecoveryPassword(FolderBiometrics binding)
    {
        if (_operation is not null) return;
        int visit = _visit;
        var secret = await ReadFingerprint(binding);
        if (secret is null) return;
        try
        {
            if (_destroyed || _away || visit != _visit) return;
            var label = Label(new string(secret), 16);
            label.SetPadding(Dp(24), Dp(16), Dp(24), Dp(16));
            var dialog = new AlertDialog.Builder(this)!.SetTitle("指纹加密文件的恢复密码")!.SetView(label)!
                .SetNeutralButton("复制恢复密码", (_, _) =>
                {
                    if (_away || _destroyed || visit != _visit || string.IsNullOrEmpty(label.Text)) return;
                    try
                    {
                        var clipboard = (ClipboardManager?)GetSystemService(ClipboardService);
                        if (clipboard is null) throw new IOException("系统剪贴板不可用。");
                        using var clip = ClipData.NewPlainText("恢复密码", label.Text)!;
                        using var extras = new Android.OS.PersistableBundle();
                        extras.PutBoolean("android.content.extra.IS_SENSITIVE", true);
                        clip.Description!.Extras = extras;
                        clipboard.PrimaryClip = clip;
                        _status.Text = "恢复密码已复制，请粘贴到密码管理器保存。";
                    }
                    catch (Exception error) { Error(error); }
                })!.SetNegativeButton("修改恢复密码", (_, _) =>
                {
                    if (!_away && !_destroyed && visit == _visit)
                        AskNewPassword("修改指纹绑定的恢复密码", "新密码用于今后指纹加密的文件。已有文件仍需旧密码，请先保存旧恢复密码。要给已有文件换密，请先解锁，再到「目录选项」修改文件密码。", async password =>
                        {
                            using var op = new CancellationTokenSource(); _operation = _biometricOperation = op;
                            try { await binding.ReplacePassword(password, op.Token); _status.Text = "已更新指纹绑定的恢复密码。"; }
                            finally { _biometricOperation = null; _operation = null; }
                        }, confirmBackup: true);
                })!.SetPositiveButton("完成", (_, _) => { })!.CreateSecure();
            dialog.DismissEvent += (_, _) => label.Text = "";
            dialog.Show();
        }
        finally { Array.Clear(secret); }
    }

    private async Task<char[]?> ReadFingerprint(FolderBiometrics binding)
    {
        using var op = new CancellationTokenSource(); _operation = _biometricOperation = op;
        try
        {
            var secret = await binding.Read(op.Token);
            if (!op.IsCancellationRequested) return secret;
            Array.Clear(secret);
        }
        catch (KeyPermanentlyInvalidatedException)
        {
            if (!_destroyed) OfferReset(binding);
        }
        catch (Exception) { if (!_destroyed) _status.Text = "指纹验证未完成，请使用文件密码。"; }
        finally { _biometricOperation = null; _operation = null; }
        return null;
    }

    private void OfferReset(FolderBiometrics binding)
    {
        new AlertDialog.Builder(this)!.SetTitle("系统指纹已变更")!
            .SetMessage("此前用指纹加密的文件需要原恢复密码。重新绑定后，新文件将使用新的恢复密码。")!
            .SetNegativeButton("使用原密码", (_, _) => ShowPasswordEntry())!
            .SetPositiveButton("重新绑定", async (_, _) =>
            {
                try
                {
                    binding.Forget();
                    BiometricSettings.Edit()!.PutBoolean("ignore-folder-bindings", true)!.Apply();
                    await EnableFingerprint();
                }
                catch (Exception error) { if (!_destroyed) Error(error); }
            })!.ShowSecure();
    }

    private async Task UnlockVisibleFiles()
    {
        if (_away || _lockingVault || _operation is not null || _destroyed || !_vaultMode) return;
        if (VaultTree is null) { DirectoryOptions(); return; }
        if (!string.IsNullOrEmpty(_passwordBox.Text)) { await Unlock(); return; }
        var binding = ActiveBinding;
        if (binding is null) { ShowPasswordEntry(); return; }
        int visit = _visit;
        var secret = await ReadFingerprint(binding);
        if (_destroyed || _away || _lockingVault || visit != _visit) { if (secret is not null) Array.Clear(secret); return; }
        if (secret is null) { _passwordRow.Visibility = ViewStates.Visible; _passwordBox.RequestFocus(); return; }
        await Unlock(secret);
    }
}
