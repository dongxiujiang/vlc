using Android.App;
using Android.Content;
using Android.Provider;
using System.Security.Cryptography;
using VaultMedia.Core;
using VaultMedia.Library;
using Uri = Android.Net.Uri;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private const int PickKeyFolder = 109, PickRecoveryKey = 110, PickRecoverySample = 111;
    private const string KeyFolderSetting = "recovery-key-folder";
    private Action? _afterKeyFolder, _keyOnReturn;
    private Uri? _importKey, _restoredSample;
    private string? KeyFolder => BiometricSettings.GetString(KeyFolderSetting, null);
    private const string KeyNotice = "恢复密钥可以打开对应的 .dx。请单独保管：同时拿到密钥和密文的人也能解密。";

    private void WithKeyFolder(Action next)
    {
        if (KeyFolder is null) ChooseKeyFolder(next);
        else next();
    }

    private void ChooseKeyFolder(Action? next)
    {
        new AlertDialog.Builder(this)!.SetTitle("选择恢复密钥保存位置")!.SetMessage(KeyNotice)!
            .SetNegativeButton("取消", (_, _) => { })!.SetPositiveButton("选择文件夹", (_, _) =>
            {
                var intent = new Intent(Intent.ActionOpenDocumentTree);
                intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission | ActivityFlags.GrantPersistableUriPermission);
                if (KeyFolder is { } old) intent.PutExtra(DocumentsContract.ExtraInitialUri, Uri.Parse(old));
                _afterKeyFolder = next;
                StartActivityForResult(intent, PickKeyFolder);
            })!.ShowSecure();
    }

    private void StartKeyImport()
    {
        new AlertDialog.Builder(this)!.SetTitle("恢复旧密钥")!.SetMessage("先选择备份的 .dxkey，再选择一份用它加密的 .dx。验证本机指纹并核对文件成功后，即可使用这把密钥。")!
            .SetNegativeButton("取消", (_, _) => { })!.SetPositiveButton("选择 .dxkey", (_, _) => PickKeyDocument(PickRecoveryKey))!.ShowSecure();
    }

    private void PickKeyDocument(int request)
    {
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable); intent.SetType("*/*");
        intent.AddFlags(ActivityFlags.GrantReadUriPermission);
        StartActivityForResult(intent, request);
    }

    private void KeyPickerResult(int request, Result result, Intent? data)
    {
        _promptOnReturn = false;
        if (result != Result.Ok || data?.Data is not { } picked)
        {
            _afterKeyFolder = _keyOnReturn = null; _importKey = null;
            _status.Text = "已取消密钥操作。";
            return;
        }
        if (request == PickKeyFolder)
        {
            var next = _afterKeyFolder; _afterKeyFolder = null;
            var grant = ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission;
            if ((data.Flags & grant) != grant) throw new IOException("请选择可读写的密钥文件夹。");
            ContentResolver!.TakePersistableUriPermission(picked, grant);
            if (!BiometricSettings.Edit()!.PutString(KeyFolderSetting, picked.ToString())!.Commit())
                throw new IOException("未能保存密钥目录。");
            _status.Text = "密钥目录已设置。";
            _keyOnReturn = next;
        }
        else if (request == PickRecoveryKey)
        {
            _importKey = picked;
            _keyOnReturn = () => new AlertDialog.Builder(this)!.SetTitle("选择用于验证的旧文件")!
                .SetMessage("选择一份应由此密钥打开的 .dx。验证只读取文件头。")!
                .SetNegativeButton("取消", (_, _) => _importKey = null)!
                .SetPositiveButton("选择 .dx", (_, _) => PickKeyDocument(PickRecoverySample))!.ShowSecure();
        }
        else if (_importKey is { } key)
        {
            _importKey = null;
            _keyOnReturn = () => _ = RestoreKey(key, picked);
        }
        PromptAfterReturn();
    }

    private void SaveVerifiedBackup(string scope, char[] secret, CancellationToken token)
    {
        var tree = Uri.Parse(KeyFolder ?? throw new IOException("请先选择密钥目录。"))!;
        string setting = "backup:" + scope;
        var resolver = ContentResolver!;
        if (BiometricSettings.GetString(setting, null) is { } old && Uri.Parse(old) is { } existing &&
            existing.Authority == tree.Authority && DocumentsContract.GetTreeDocumentId(existing) == DocumentsContract.GetTreeDocumentId(tree))
        {
            try
            {
                using var source = resolver.OpenInputStream(existing);
                if (source is not null && RecoveryKeyFile.Matches(source, secret)) return;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or Java.IO.IOException or System.Text.DecoderFallbackException) { }
        }
        token.ThrowIfCancellationRequested();
        var parent = DocumentsContract.BuildDocumentUriUsingTree(tree, DocumentsContract.GetTreeDocumentId(tree))!;
        string name = $"VaultMedia-{Guid.NewGuid():N}.dxkey";
        var document = DocumentsContract.CreateDocument(resolver, parent, "application/octet-stream", name)
            ?? throw new IOException("密钥目录不可写。");
        try
        {
            using (var output = resolver.OpenOutputStream(document, "w") ?? throw new IOException("密钥文件无法写入。"))
                RecoveryKeyFile.Write(output, secret);
            using (var check = resolver.OpenInputStream(document) ?? throw new IOException("无法回读密钥文件。"))
                if (!RecoveryKeyFile.Matches(check, secret)) throw new IOException("备份密钥与本次加密凭据不一致。");
        }
        catch
        {
            try { DocumentsContract.DeleteDocument(resolver, document); } catch (Exception) { }
            throw;
        }
        if (!BiometricSettings.Edit()!.PutString(setting, document.ToString())!.Commit())
            throw new IOException("已写出密钥，未能记录备份位置。");
    }

    private async Task WithBackedKey(bool fresh, Func<char[], Task>? next)
    {
        if (_operation is not null || _away || _destroyed) return;
        int visit = _visit;
        using var op = new CancellationTokenSource(); _operation = _biometricOperation = op;
        string previous = ActiveScope;
        bool create = fresh || ActiveBinding is null;
        string scope = create ? "key-" + Guid.NewGuid().ToString("N") : previous;
        var binding = new FolderBiometrics(this, scope);
        char[] secret = [];
        try
        {
            try
            {
                if (create)
                {
                    byte[] random = RandomNumberGenerator.GetBytes(32);
                    try { secret = new char[43]; System.Buffers.Text.Base64Url.EncodeToChars(random, secret); }
                    finally { CryptographicOperations.ZeroMemory(random); }
                    await binding.Bind(secret, op.Token);
                }
                else secret = await binding.Read(op.Token);
                op.Token.ThrowIfCancellationRequested();
                await Task.Run(() => SaveVerifiedBackup(scope, secret, op.Token), op.Token);
                op.Token.ThrowIfCancellationRequested();
                if (_destroyed || _away || visit != _visit) return;
                if (create || BiometricSettings.GetString("active-key", null) is null) ActivateScope(scope, previous);
                _status.Text = "恢复密钥已保存并回读校验。";
            }
            finally
            {
                try { if (create && ActiveScope != scope) binding.Forget(); }
                finally { _operation = _biometricOperation = null; }
            }
            if (next is not null) await next(secret);
        }
        catch (OperationCanceledException) { if (!_away && !_destroyed) _status.Text = "指纹或备份操作已取消。"; }
        catch (Exception error) { if (!_away && !_destroyed) _status.Text = $"操作未完成：{error.Message} 可从锁图标更改备份目录或导入密钥。"; }
        finally { Array.Clear(secret); }
    }

    private async Task RestoreKey(Uri key, Uri sample)
    {
        if (_operation is not null || _away || _destroyed) return;
        using var op = new CancellationTokenSource(); _operation = _biometricOperation = op;
        string previous = ActiveScope;
        string scope = "key-" + Guid.NewGuid().ToString("N");
        var binding = new FolderBiometrics(this, scope);
        char[] secret = [];
        try
        {
            secret = await Task.Run(() =>
            {
                using var input = ContentResolver!.OpenInputStream(key) ?? throw new IOException("无法读取密钥备份。");
                return RecoveryKeyFile.Read(input);
            }, op.Token);
            op.Token.ThrowIfCancellationRequested();
            await binding.Bind(secret, op.Token);
            await Task.Run(() =>
            {
                var file = _documents.Media(sample);
                if (!file.IsEncrypted) throw new IOException("请选择一份 .dx 密文。");
                using var input = file.Open();
                EncryptedMediaStream.AuthenticateHeader(input, secret);
            }, op.Token);
            op.Token.ThrowIfCancellationRequested();
            await ClearUnlock();
            op.Token.ThrowIfCancellationRequested();
            ActivateScope(scope, previous);
            _restoredSample = sample;
            _status.Text = "密钥已恢复并绑定本机指纹。选择密文目录，点解锁即可继续。";
        }
        catch (CryptographicException) { _status.Text = "密钥与所选 .dx 不匹配，或文件头损坏。"; }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_destroyed && !_away) Error(error); }
        finally
        {
            Array.Clear(secret);
            try { if (ActiveScope != scope) binding.Forget(); }
            catch (Exception error) { if (!_away && !_destroyed) Error(error); }
            finally { _biometricOperation = _operation = null; }
        }
    }
}
