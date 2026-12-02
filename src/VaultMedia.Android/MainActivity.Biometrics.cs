using Android.App;
using Android.Content;
using Android.Security.Keystore;
using System.Security.Cryptography;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private const string DefaultScope = "device-default-v1";
    private ISharedPreferences BiometricSettings => GetSharedPreferences("fingerprint-options", FileCreationMode.Private)!;
    private string ActiveScope
    {
        get
        {
            if (BiometricSettings.GetString("active-key", null) is { } saved) return saved;
            if (new FolderBiometrics(this, DefaultScope).IsBound ||
                BiometricSettings.GetBoolean("ignore-folder-bindings", false)) return DefaultScope;
            string legacy = _preferences.LastFolder ?? "local";
            return new FolderBiometrics(this, legacy).IsBound ? legacy : DefaultScope;
        }
    }
    private FolderBiometrics? ActiveBinding
    {
        get { var binding = new FolderBiometrics(this, ActiveScope); return binding.IsBound ? binding : null; }
    }

    private void StartFingerprintFlow()
    {
        if (ActiveBinding is not null)
        {
            if (_vaultMode && VaultTree is not null) { _promptOnReturn = true; PromptAfterReturn(); }
        }
        else if (!BiometricSettings.GetBoolean("key-setup-seen", false)) FingerprintOptions(true);
    }

    private void FingerprintOptions(bool firstRun)
    {
        if (_operation is not null || _destroyed) return;
        var choices = new List<string> { "选择密钥备份目录", "从 .dxkey 恢复指纹绑定" };
        choices.Add(ActiveBinding is null ? "新建指纹密钥并备份" : "备份当前指纹密钥");
        var others = OtherScopes();
        if (others.Length > 0) choices.Add("切换已绑定的密钥");
        var dialog = new AlertDialog.Builder(this)!.SetTitle("指纹与恢复密钥")!
            .SetItems(choices.ToArray(), (_, e) =>
            {
                if (e.Which == 0) ChooseKeyFolder(null);
                else if (e.Which == 1) StartKeyImport();
                else if (e.Which == 2) WithKeyFolder(() => _ = WithBackedKey(false, null));
                else ChooseBinding(others);
            })!.SetNegativeButton("关闭", (_, _) => { })!.CreateSecure();
        if (firstRun) dialog.DismissEvent += (_, _) => BiometricSettings.Edit()!.PutBoolean("key-setup-seen", true)!.Apply();
        dialog.Show();
    }

    private string[] OtherScopes() => (BiometricSettings.GetStringSet("known-keys", null) ?? new HashSet<string>())
        .Where(s => s != ActiveScope && new FolderBiometrics(this, s).IsBound).Order().ToArray();

    private void ActivateScope(string scope, string previous)
    {
        _restoredSample = null;
        var scopes = new HashSet<string>(BiometricSettings.GetStringSet("known-keys", null) ?? new HashSet<string>()) { scope };
        if (new FolderBiometrics(this, previous).IsBound) scopes.Add(previous);
        if (!BiometricSettings.Edit()!.PutStringSet("known-keys", scopes)!.PutString("active-key", scope)!.Commit())
            throw new IOException("未能保存当前指纹绑定。");
    }

    private void ChooseBinding(string[] scopes)
    {
        string LabelFor(string s) => s.StartsWith("key-", StringComparison.Ordinal) ? "指纹密钥 " + s[4..12] : "升级前的指纹密钥";
        new AlertDialog.Builder(this)!.SetTitle("切换指纹密钥")!.SetItems(scopes.Select(LabelFor).ToArray(), async (_, e) =>
        {
            var scope = scopes[e.Which];
            char[]? secret = await ReadFingerprint(new(this, scope));
            if (secret is null) return;
            Array.Clear(secret);
            try
            {
                ActivateScope(scope, ActiveScope);
                if (_vaultMode) await ChangeMode(true, _temporaryVault, force: true, prompt: false);
                _status.Text = "已切换密钥，请重新点解锁。";
            }
            catch (Exception error) { Error(error); }
        })!.SetNegativeButton("取消", (_, _) => { })!.ShowSecure();
    }

    private async Task<char[]?> ReadFingerprint(FolderBiometrics binding)
    {
        if (_operation is not null || _away || _destroyed) return null;
        using var op = new CancellationTokenSource(); _operation = _biometricOperation = op;
        try
        {
            var secret = await binding.Read(op.Token);
            if (!op.IsCancellationRequested && !_away && !_destroyed) return secret;
            Array.Clear(secret);
        }
        catch (KeyPermanentlyInvalidatedException) { _status.Text = "指纹绑定已失效，请从右上角锁图标导入 .dxkey。"; }
        catch (Exception) { if (!_destroyed) _status.Text = "指纹验证未完成。"; }
        finally { _biometricOperation = null; _operation = null; }
        return null;
    }

    private async Task UnlockVisibleFiles()
    {
        if (_away || _lockingVault || _operation is not null || _destroyed || !_vaultMode) return;
        if (VaultTree is null) { DirectoryOptions(); return; }
        if (ActiveBinding is not { } binding) { FingerprintOptions(false); return; }
        int visit = _visit;
        var secret = await ReadFingerprint(binding);
        if (secret is null) return;
        if (_destroyed || _away || _lockingVault || visit != _visit) { Array.Clear(secret); return; }
        await Unlock(secret);
    }
}
