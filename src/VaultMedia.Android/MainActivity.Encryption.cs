using Android.App;
using Android.Content;
using Android.Provider;
using Android.Text;
using Android.Widget;
using VaultMedia.Core;
using VaultMedia.Library;
using Uri = Android.Net.Uri;
using Path = System.IO.Path;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private readonly HashSet<string> _selected = [];
    private bool _selecting;
    private void SelectForEncryption()
    {
        if (_operation is not null) return;
        if (!_selecting)
        {
            if (!_adapter.Items.Any(s => !s.IsEncrypted)) { Pick(PickOriginal); return; }
            StartSelection([]); return;
        }
        var files = _adapter.Items.Where(s => !s.IsEncrypted && _selected.Contains(s.Id)).ToArray();
        if (files.Length == 0) { _status.Text = "请至少选择一个普通媒体文件。"; return; }
        AskEncryptionPassword(files);
    }

    private void StartSelection(IEnumerable<MediaSource> files)
    {
        _selecting = true;
        _adapter.Selection = _selected;
        var originals = files.Where(file => !file.IsEncrypted).ToArray();
        foreach (var file in originals) _selected.Add(file.Id);
        Add(originals);
        _status.Text = "勾选列表中的文件，或点「添加文件」，选好后点「确认」。";
    }

    private void ToggleSelected(MediaSource file)
    {
        if (file.IsEncrypted) return;
        if (!_selected.Remove(file.Id)) _selected.Add(file.Id);
        _adapter.NotifyDataSetChanged();
    }

    private void EndSelection()
    {
        _selecting = false; _selected.Clear(); _adapter.Selection = null; _adapter.NotifyDataSetChanged();
        _status.Text = "点按媒体播放，或点「多选加密」选择文件。";
    }

    private async Task UnlockCurrentSelection()
    {
        using var op = new CancellationTokenSource(); _operation = op;
        try { await RevealEncrypted(op.Token); }
        finally { _operation = null; }
    }

    private const int PickOutput = 104;
    private MediaSource[] _choosingOutput = [];
    private char[] _draftPassword = [];
    private bool _passwordOutput, _deleteOutput;

    private void ChooseOutput(MediaSource[] files, bool deleteOriginal)
    {
        _choosingOutput = files; _deleteOutput = deleteOriginal;
        var intent = new Intent(Intent.ActionOpenDocumentTree);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
        if (_preferences.LastFolder is { } folder)
            intent.PutExtra(DocumentsContract.ExtraInitialUri, Uri.Parse(folder));
        StartActivityForResult(intent, PickOutput);
    }

    private void AskEncryptionPassword(MediaSource[] files, Uri? output = null, bool usePassword = false, bool deleteOriginal = false)
    {
        if (files.Any(s => s.IsEncrypted)) { _status.Text = "请选择尚未加密的音视频文件。"; return; }
        // A single-document grant cannot authorize writing to its siblings.
        if (output is null && files.Any(s => s.ParentId is null))
        {
            _status.Text = "请选择保存加密副本的文件夹。";
            _passwordOutput = usePassword; ChooseOutput(files, deleteOriginal);
            return;
        }
        var panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        panel.SetPadding(Dp(20), Dp(8), Dp(20), 0);
        panel.AddView(Label(files.Length == 1 ? files[0].DisplayName : $"已选择 {files.Length} 个文件", 15));
        string target = output is null ? "各文件所在目录" : DocumentsContract.GetDocumentId(output) ?? "所选文件夹";
        panel.AddView(Label($"保存到：{target}", 14));
        var remove = new CheckBox(this) { Text = "加密成功后删除源文件", Checked = deleteOriginal };
        panel.AddView(remove);
        if (!usePassword && ActiveBinding is { } binding)
        {
            var manual = Button("改用文件密码", () => { });
            panel.AddView(manual);
            var biometricDialog = new AlertDialog.Builder(this)!.SetTitle("加密文件")!.SetView(panel)!
                .SetNegativeButton("取消", (_, _) => { })!
                .SetNeutralButton("更改目录", (_, _) => { _passwordOutput = false; ChooseOutput(files, remove.Checked); })!
                .SetPositiveButton("指纹确认加密", async (_, _) =>
                {
                    var secret = await ReadFingerprint(binding);
                    if (_destroyed) { if (secret is not null) Array.Clear(secret); return; }
                    if (secret is null) { AskEncryptionPassword(files, output, true, remove.Checked); return; }
                    await EncryptConfirmed(files, output, secret, remove.Checked);
                })!.Create()!;
            manual.Click += (_, _) => { biometricDialog.Dismiss(); AskEncryptionPassword(files, output, true, remove.Checked); };
            biometricDialog.Show();
            return;
        }
        var password = new EditText(this) { Hint = "设置文件密码（至少 8 个字符）", InputType = InputTypes.ClassText | InputTypes.TextVariationPassword, ImportantForAutofill = Android.Views.ImportantForAutofill.NoExcludeDescendants };
        password.SetSingleLine(true); password.Text = new string(_draftPassword); Array.Clear(_draftPassword); _draftPassword = []; panel.AddView(password);
        var dialog = new AlertDialog.Builder(this)!.SetTitle("加密文件")!.SetView(panel)!
            .SetNegativeButton("取消", (_, _) => { })!
            .SetNeutralButton("更改目录", (_, _) =>
            {
                Array.Clear(_draftPassword); _draftPassword = (password.Text ?? "").ToCharArray();
                password.Text = ""; _passwordOutput = true; ChooseOutput(files, remove.Checked);
            })!
            .SetPositiveButton("确认加密", async (_, _) =>
            {
                var secret = (password.Text ?? "").ToCharArray();
                password.Text = "";
                await EncryptConfirmed(files, output, secret, remove.Checked);
            })!.Create()!;
        dialog.Show();
        var confirm = dialog.GetButton((int)DialogButtonType.Positive)!;
        confirm.Enabled = (password.Text?.Length ?? 0) >= 8;
        password.TextChanged += (_, _) => confirm.Enabled = (password.Text?.Length ?? 0) >= 8;
    }

    private async Task EncryptConfirmed(MediaSource[] files, Uri? output, char[] secret, bool deleteOriginal)
    {
        EndSelection();
        try { await EncryptFiles(files, output, secret, deleteOriginal); }
        catch (OperationCanceledException) { if (!_destroyed) _status.Text = "已取消，已完成的文件已保留。"; }
        catch (Exception error) { if (!_destroyed) Error(error); }
        finally { Array.Clear(secret); }
    }

    private async Task EncryptFiles(MediaSource[] files, Uri? output, char[] secret, bool deleteOriginal)
    {
        if (_operation is not null) return;
        using var op = new CancellationTokenSource(); _operation = op;
        CancelPreviews(); _import.Enabled = false; _progress.Visibility = Android.Views.ViewStates.Visible;
        var staging = new DirectoryInfo(Path.Combine(CacheDir!.AbsolutePath, "encrypt-" + Guid.NewGuid().ToString("N")));
        int done = 0, failed = 0, deleted = 0;
        string? firstError = null;
        try
        {
            staging.Create();
            for (int filesIndex = 0; filesIndex < files.Length; filesIndex++)
            {
                var file = files[filesIndex];
                op.Token.ThrowIfCancellationRequested();
                _status.Text = $"正在加密 {filesIndex + 1}/{files.Length}：{file.DisplayName}";
                var progress = new Progress<BatchProgress>(p =>
                {
                    if (!_destroyed && _operation == op) _progress.Progress = p.TotalBytes <= 0 ? 0 : (int)(100.0 * p.CompletedBytes / p.TotalBytes);
                });
                string? temporary = null;
                try
                {
                    var result = (await BatchEncryptor.RunAsync([file], staging.FullName, secret, progress, op.Token))[0];
                    temporary = result.OutputPath ?? throw new IOException(result.Error);
                    var dest = output ?? Uri.Parse(file.ParentId!)!;
                    var saved = await Task.Run(() => _documents.WriteEncrypted(temporary, dest, op.Token), op.Token);
                    _encryptedFiles[saved.Id] = saved; done++;
                    if (deleteOriginal)
                    {
                        _status.Text = $"正在校验加密副本：{file.DisplayName}";
                        await Task.Run(() => BatchEncryptor.VerifyAndDeleteOriginal(file, saved, secret, _documents.DeleteOriginal, op.Token), op.Token);
                        deleted++;
                        _adapter.Items.RemoveAll(item => item.Id == file.Id);
                        _adapter.NotifyDataSetChanged();
                        if (_currentSource?.Id == file.Id) await Stop();
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or Java.Lang.SecurityException
                    or Java.IO.IOException or ArgumentException or System.Security.Cryptography.CryptographicException or Java.Lang.RuntimeException or InvalidDataException)
                {
                    failed++; firstError ??= $"{file.DisplayName}：{e.Message}";
                }
                finally { if (temporary is not null) File.Delete(temporary); }
            }
            _passwordRow.Visibility = Android.Views.ViewStates.Visible;
            _status.Text = $"已保存 {done} 份加密副本。" + (deleteOriginal ? $"已删除 {deleted} 个源文件。" : "") + (failed == 0 ? "点解锁即可预览。" : $"{failed} 项失败。{firstError}");
        }
        finally
        {
            _operation = null; if (staging.Exists) staging.Delete();
            if (!_destroyed) { _progress.Visibility = Android.Views.ViewStates.Gone; _import.Enabled = true; }
        }
    }

    private async Task RevealEncrypted(CancellationToken token)
    {
        var files = _encryptedFiles.Values.ToArray();
        var secret = _password;
        var (matches, authFailed, invalid, unreadable) = await Task.Run(() =>
        {
            var verified = new List<MediaSource>();
            int auth = 0, format = 0, read = 0;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var stream = new EncryptedMediaStream(file.Open(), secret);
                    // Opening the stream authenticates the file header with this password.
                    verified.Add(file);
                }
                catch (System.Security.Cryptography.CryptographicException) { auth++; }
                catch (Exception e) when (e is InvalidDataException or EndOfStreamException or OverflowException) { format++; }
                catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException
                    or Java.IO.IOException or Java.Lang.RuntimeException) { read++; }
            }
            return (verified, auth, format, read);
        }, token);
        token.ThrowIfCancellationRequested();
        _adapter.Items.RemoveAll(s => s.IsEncrypted); _adapter.Items.AddRange(matches); _adapter.NotifyDataSetChanged();
        _status.Text = $"已解锁 {matches.Count}/{files.Length} 个加密文件。" +
            (authFailed > 0 ? $" {authFailed} 项认证失败，请输入加密当时的文件密码。" : "") +
            (invalid > 0 ? $" {invalid} 项格式或长度异常。" : "") +
            (unreadable > 0 ? $" {unreadable} 项无法读取，请重新授权文件夹。" : "");
        if (matches.Count < files.Length) _passwordRow.Visibility = Android.Views.ViewStates.Visible;
    }
}
