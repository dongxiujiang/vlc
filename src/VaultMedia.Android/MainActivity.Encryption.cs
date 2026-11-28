using Android.App;
using Android.Content;
using Android.Provider;
using Android.Text;
using Android.Widget;
using VaultMedia.Core;
using VaultMedia.Library;
using Uri = Android.Net.Uri;
using Android.Views;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private readonly HashSet<string> _selected = [];
    private bool _selecting;
    private bool _encryptingBatch;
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
        if (files.All(file => file.Size >= 0))
        {
            long bytes = files.Sum(file => MediaEncryptor.GetEncryptedLength(file.Size));
            panel.AddView(Label($"预计生成 {bytes / 1073741824d:F2} GiB 密文。保留源文件时需预留这部分空间。", 13));
        }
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
        if (!deleteOriginal && files.All(f => f.Size >= 0))
        {
            var directories = files.Select(f => (output ?? Uri.Parse(f.ParentId!)!).ToString()).Distinct().ToArray();
            long? available = null;
            foreach (var directory in directories)
            {
                available = DocumentAccess.AvailableBytes(Uri.Parse(directory)!);
                if (available is null) break;
            }
            long required = files.Sum(f => MediaEncryptor.GetEncryptedLength(f.Size));
            if (available < required)
            {
                _status.Text = $"空间不足，整批需要 {required / 1073741824d:F2} GiB，可用 {available / 1073741824d:F2} GiB。请选择其他目录或减少文件数。";
                return;
            }
        }
        using var op = new CancellationTokenSource(); _operation = op;
        _encryptingBatch = true;
        CancelPreviews(); _import.Enabled = false; _progress.Visibility = Android.Views.ViewStates.Visible;
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        int done = 0, attempted = 0, failed = 0, deleted = 0;
        string? firstError = null;
        try
        {
            _progress.Progress = 0;
            for (int filesIndex = 0; filesIndex < files.Length; filesIndex++)
            {
                var file = files[filesIndex];
                op.Token.ThrowIfCancellationRequested();
                _status.Text = $"正在加密 {filesIndex + 1}/{files.Length}：{file.DisplayName}";
                int number = attempted = filesIndex + 1;
                bool verifying = false;
                var progress = new Progress<EncryptionProgress>(p =>
                {
                    if (_destroyed || _operation != op || number != filesIndex + 1) return;
                    int percent = p.TotalBytes == 0 ? 100 : (int)(100d * p.CompletedBytes / p.TotalBytes);
                    _progress.Progress = percent;
                    _status.Text = $"{(verifying ? "正在校验" : "正在加密")} {number}/{files.Length} · {percent}% · {file.DisplayName}";
                });
                try
                {
                    var dest = output ?? Uri.Parse(file.ParentId!)!;
                    var saved = await Task.Run(() => _documents.WriteEncrypted(file, dest, secret, progress, op.Token), op.Token);
                    _encryptedFiles[saved.Id] = saved; done++;
                    if (deleteOriginal)
                    {
                        verifying = true;
                        _progress.Progress = 0;
                        _status.Text = $"正在校验加密副本：{file.DisplayName}";
                        await Task.Run(() => BatchEncryptor.VerifyAndDeleteOriginal(file, saved, secret, _documents.DeleteOriginal, op.Token, progress), op.Token);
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
                    if (e is IOException or Java.IO.IOException) break;
                }
            }
            _passwordRow.Visibility = Android.Views.ViewStates.Visible;
            _status.Text = $"共 {files.Length} 项，已保存 {done} 份加密副本。" + (deleteOriginal ? $"已删除 {deleted} 个源文件。" : "") + (failed == 0 ? "点解锁即可预览。" : $"{failed} 项失败，{files.Length - attempted} 项未处理。{firstError}");
        }
        catch (OperationCanceledException) when (op.IsCancellationRequested)
        {
            if (!_destroyed) _status.Text = $"已取消。已保存 {done}/{files.Length} 份密文，已删除 {deleted} 个校验通过的源文件。";
        }
        finally
        {
            _operation = null;
            _encryptingBatch = false;
            if (!_destroyed)
            {
                Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
                if (_encryptedFiles.Count > 0) _passwordRow.Visibility = ViewStates.Visible;
                _progress.Visibility = Android.Views.ViewStates.Gone;
                _import.Enabled = true;
            }
        }
    }

    private async Task RevealEncrypted(CancellationToken token)
    {
        var files = _encryptedFiles.Values.ToArray();
        var secret = _password;
        var progress = new Progress<int>(n =>
        {
            if (!_destroyed && !token.IsCancellationRequested && ReferenceEquals(_password, secret) && _operation is not null)
                _status.Text = $"正在解锁 {n}/{files.Length} 个加密文件…";
        });
        var (matches, authFailed, invalid, unreadable) = await Task.Run(() =>
        {
            var verified = new List<MediaSource>();
            int auth = 0, format = 0, read = 0;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                ((IProgress<int>)progress).Report(verified.Count + auth + format + read + 1);
                try
                {
                    using var stream = file.Open();
                    EncryptedMediaStream.AuthenticateHeader(stream, secret);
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
