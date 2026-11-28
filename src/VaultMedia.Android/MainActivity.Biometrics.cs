using Android.App;
using Android.Security.Keystore;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private void FingerprintOptions()
    {
        if (_operation is not null) return;
        var binding = new FolderBiometrics(this, _preferences.LastFolder ?? "local");
        if (!binding.HasSensor) { _status.Text = "未检测到指纹传感器，请输入文件密码解锁。"; return; }
        if (!binding.IsBound)
        {
            if (_password.Length == 0 || !_adapter.Items.Any(s => s.IsEncrypted))
            {
                _status.Text = "首次绑定指纹，请先用文件密码解锁当前目录中的加密文件。"; return;
            }
            new AlertDialog.Builder(this)!.SetTitle("为当前目录启用指纹？")!
                .SetMessage("本机将加密保存本次验证过的文件密码。以后可用系统生物识别打开使用该密码的文件。")!
                .SetNegativeButton("取消", (_, _) => { })!
                .SetPositiveButton("启用指纹", (_, _) => _ = BiometricUnlock(binding, true))!.Show();
            return;
        }
        new AlertDialog.Builder(this)!.SetTitle("当前目录的指纹绑定")!
            .SetPositiveButton("指纹解锁", (_, _) => _ = BiometricUnlock(binding, false))!
            .SetNegativeButton("取消", (_, _) => { })!
            .SetNeutralButton("移除绑定", (_, _) =>
            {
                try { binding.Forget(); _status.Text = "已移除本机当前目录的指纹绑定。"; }
                catch (Exception e) { Error(e); }
            })!.Show();
    }

    private async Task BiometricUnlock(FolderBiometrics binding, bool enable)
    {
        if (_operation is not null) return;
        using var op = new CancellationTokenSource(); _operation = op;
        char[]? secret = null;
        try
        {
            if (enable) { await binding.Bind(_password, op.Token); _status.Text = "当前目录已启用指纹解锁。"; }
            else secret = await binding.Read(op.Token);
        }
        catch (KeyPermanentlyInvalidatedException)
        {
            _status.Text = "系统指纹已变更，请移除绑定并用文件密码重新启用。";
        }
        catch (OperationCanceledException) { if (!_destroyed) _status.Text = "已取消指纹验证。"; }
        catch (Exception error) { if (!_destroyed) _status.Text = $"指纹验证未完成：{error.Message} 可使用文件密码。"; }
        finally { _operation = null; }
        if (secret is null) return;
        if (_destroyed) { Array.Clear(secret); return; }
        await Unlock(secret);
    }
}
