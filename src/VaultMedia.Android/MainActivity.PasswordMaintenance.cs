using Android.App;
using Android.Content;
using Android.Provider;
using Android.Text;
using Android.Views;
using Android.Widget;
using VaultMedia.Library;
using Uri = Android.Net.Uri;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private const int PickInspect = 108;
    private Uri[]? _inspectionUris;
    private readonly List<CipherCheck> _failedFiles = [];
    private Button _failedButton = null!;

    private async Task AcceptInspectionSelection(Intent data)
    {
        var uris = data.ClipData is { } clips
            ? Enumerable.Range(0, clips.ItemCount).Select(i => clips.GetItemAt(i)!.Uri!).Distinct().ToArray()
            : data.Data is { } one ? [one] : Array.Empty<Uri>();
        if (uris.Length == 0 || !_vaultMode) return;
        _promptOnReturn = false;
        await ChangeMode(true, _temporaryVault, force: true, prompt: false);
        if (_destroyed) return;
        _inspectionUris = uris;
        _proofFile = null;
        _promptOnReturn = false;
        _status.Text = "输入要检查的恢复密码或文件密码，再点解锁。仅检查手动选中的 .dx。";
    }

    private IEnumerable<MediaSource> InspectPicked(Uri tree, Uri[] picked, CancellationToken token)
    {
        var parent = DocumentsContract.BuildDocumentUriUsingTree(tree, DocumentsContract.GetTreeDocumentId(tree))!;
        foreach (var selected in picked)
        {
            token.ThrowIfCancellationRequested();
            if (selected.Authority != tree.Authority || !DocumentsContract.IsDocumentUri(this, selected))
                throw new IOException("请选择当前密文目录中的 .dx 文件。");
            var child = DocumentsContract.BuildDocumentUriUsingTree(tree, DocumentsContract.GetDocumentId(selected))!;
            if (OperatingSystem.IsAndroidVersionAtLeast(29) && !DocumentsContract.IsChildDocument(ContentResolver!, parent, child))
                throw new IOException("文件不在当前密文目录中。");
            var file = _documents.Media(child);
            if (!file.IsEncrypted) throw new IOException("手动检查只支持 .dx 文件。");
            yield return file;
        }
    }

    private void AskNewPassword(string title, string message, Func<char[], Task> save, bool confirmBackup = false)
    {
        if (_operation is not null || _away || _destroyed) return;
        int visit = _visit;
        var panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        panel.SetPadding(Dp(20), Dp(8), Dp(20), 0);
        EditText Field(string hint)
        {
            var field = new EditText(this) { Hint = hint, InputType = InputTypes.ClassText | InputTypes.TextVariationPassword,
                ImportantForAutofill = ImportantForAutofill.NoExcludeDescendants };
            field.SetSingleLine(true); panel.AddView(field); return field;
        }
        var first = Field("新密码（至少 8 个字符）");
        var repeat = Field("再次输入新密码");
        CheckBox? backedUp = null;
        if (confirmBackup)
        {
            backedUp = new CheckBox(this) { Text = "我已保存旧恢复密码" };
            panel.AddView(backedUp);
        }
        bool Ready() => (first.Text?.Length ?? 0) >= 8 && first.Text == repeat.Text && (backedUp?.Checked ?? true);
        var dialog = new AlertDialog.Builder(this)!.SetTitle(title)!.SetMessage(message)!.SetView(panel)!
            .SetNegativeButton("取消", (_, _) => { })!.SetPositiveButton("保存新密码", async (_, _) =>
            {
                if (_away || _destroyed || visit != _visit || _operation is not null) return;
                var value = (first.Text ?? "").ToCharArray();
                try { if (Ready()) await save(value); }
                catch (OperationCanceledException) { }
                catch (Exception error) { if (!_away && !_destroyed) Error(error); }
                finally { Array.Clear(value); }
            })!.CreateSecure();
        dialog.DismissEvent += (_, _) => { first.Text = ""; repeat.Text = ""; };
        dialog.Show();
        var confirm = dialog.GetButton((int)DialogButtonType.Positive)!;
        void Validate() => confirm.Enabled = Ready();
        if (backedUp is not null) backedUp.CheckedChange += (_, _) => Validate();
        first.TextChanged += (_, _) => Validate(); repeat.TextChanged += (_, _) => Validate(); Validate();
    }

    private void ChooseItems(string title, string[] names, string action, Action<int[]> next)
    {
        int visit = _visit;
        bool[] selected = new bool[names.Length];
        var dialog = new AlertDialog.Builder(this)!.SetTitle(title)!
            .SetMultiChoiceItems(names, selected, (_, e) => selected[e.Which] = e.IsChecked)!
            .SetNegativeButton("取消", (_, _) => { })!.SetNeutralButton("全选", (_, _) => { })!
            .SetPositiveButton(action, (_, _) =>
            {
                var indices = Enumerable.Range(0, selected.Length).Where(i => selected[i]).ToArray();
                if (indices.Length > 0 && !_away && !_destroyed && _authenticated && visit == _visit) next(indices);
            })!.CreateSecure();
        dialog.Show();
        var all = dialog.GetButton((int)DialogButtonType.Neutral)!;
        all.SetOnClickListener(new ClickAction(() =>
        {
            bool check = !selected.All(s => s);
            Array.Fill(selected, check);
            for (int i = 0; i < names.Length; i++) dialog.ListView!.SetItemChecked(i, check);
            all.Text = check ? "取消全选" : "全选";
        }));
    }

    private sealed class ClickAction(Action action) : Java.Lang.Object, View.IOnClickListener
    { public void OnClick(View? view) => action(); }

    private static string DiskPath(MediaSource file) => DocumentsContract.GetDocumentId(Uri.Parse(file.Id)) ?? file.DisplayName;

    private async Task CheckPayloads()
    {
        if (_operation is not null || !_authenticated) return;
        using var op = new CancellationTokenSource(); _operation = op;
        try
        {
            CancelPreviews();
            await Task.WhenAll(_pending.ToArray());
            if (_currentSource?.IsEncrypted == true) await Stop();
            _status.Text = "正在逐段校验密文内容，大文件需要较长时间。";
            await RevealEncrypted(op.Token, verifyContent: true);
        }
        catch (OperationCanceledException) { if (_authenticated) _status.Text = "已取消完整校验。"; }
        catch (Exception error) { if (_authenticated) Error(error); }
        finally { _operation = null; }
    }

    private void ShowFailedFiles()
    {
        if (!_authenticated || _operation is not null || _failedFiles.Count == 0) return;
        var failures = _failedFiles.ToArray();
        ChooseItems("当前凭据未解锁的文件", failures.Select(f => $"{DiskPath(f.File)}\n{f.Reason}").ToArray(),
            "检查所选", indices =>
            {
                var selected = indices.Select(i => failures[i]).Where(f => f.HeaderHash is not null).ToArray();
                if (selected.Length == 0) { _status.Text = "所选文件均暂时无法读取，请检查目录权限。"; return; }
                int visit = _visit;
                new AlertDialog.Builder(this)!.SetTitle($"永久删除 {selected.Length} 个密文？")!
                    .SetMessage("换用原密码仍可能打开这些文件。删除后无法撤销。\n\n" +
                        string.Join("\n", selected.Select(f => DiskPath(f.File))))!
                    .SetNegativeButton("取消", (_, _) => { })!
                    .SetPositiveButton($"删除 {selected.Length} 项", async (_, _) =>
                    {
                        if (_authenticated && !_destroyed && !_away && visit == _visit) await DeleteFailedFiles(selected);
                    })!.ShowSecure();
            });
    }

    private async Task DeleteFailedFiles(CipherCheck[] selected)
    {
        if (_operation is not null) return;
        using var op = new CancellationTokenSource(); _operation = op;
        int removed = 0;
        try
        {
            foreach (var entry in selected)
            {
                op.Token.ThrowIfCancellationRequested();
                try
                {
                    bool deleted = await Task.Run(() =>
                    {
                        if (!entry.StillFails(_password, op.Token)) return false;
                        op.Token.ThrowIfCancellationRequested();
                        _documents.DeleteOriginal(entry.File);
                        return true;
                    }, op.Token);
                    if (!deleted) continue;
                    removed++;
                    _failedFiles.Remove(entry); _encryptedFiles.Remove(entry.File.Id); ForgetHistoryFile(entry.File.Id);
                }
                catch (Exception e) when (e is not OperationCanceledException) { }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _operation = null;
            if (!_destroyed && _authenticated)
            {
                RefreshLibrary();
                _status.Text = $"已删除 {removed} 项，跳过或删除失败 {selected.Length - removed} 项。";
            }
        }
    }

    private void ChooseFilesToRekey()
    {
        if (!_authenticated || _scannedTree is null || _operation is not null) return;
        var files = _adapter.Items.Where(f => f.IsEncrypted).ToArray();
        ChooseItems("选择要修改密码的文件", files.Select(f => $"{f.DisplayName}\n{DiskPath(f)}").ToArray(),
            "下一步", indices =>
            {
                var selected = indices.Select(i => files[i]).ToArray();
                AskNewPassword($"修改 {selected.Length} 个文件的密码",
                    "逐个生成新密文并校验内容，再删除对应旧密文。每次需留出一个文件的空间。修改后请使用新文件密码解锁。", password => RekeyFiles(selected, password));
            });
    }

    private async Task RekeyFiles(MediaSource[] files, char[] password)
    {
        if (_operation is not null || !_authenticated || _scannedTree is not { } tree) return;
        if (password.AsSpan().SequenceEqual(_password)) { _status.Text = "新密码与当前密码相同。"; return; }
        using var op = new CancellationTokenSource(); _operation = op;
        int done = 0;
        bool allMatched = files.Length == _adapter.Items.Count(f => f.IsEncrypted);
        string? issue = null;
        try
        {
            CancelPreviews(); await Task.WhenAll(_pending.ToArray());
            if (_currentSource?.IsEncrypted == true) await Stop();
            foreach (var file in files)
            {
                op.Token.ThrowIfCancellationRequested();
                var disk = _encryptedFiles[file.Id];
                _status.Text = $"修改密码 {done + 1}/{files.Length} · {file.DisplayName}";
                var destination = Uri.Parse(disk.ParentId!)!;
                var saved = await Task.Run(() =>
                {
                    string key = "";
                    var updated = BatchEncryptor.ChangeFilePassword(disk, _password, password,
                        plain => _documents.WriteEncrypted(plain, destination, password, null, op.Token),
                        copy =>
                        {
                            key = copy.Fingerprint();
                            _originalNames.Remember(key, file.DisplayName);
                            if (done == 0) RememberProof(tree.ToString()!, password);
                            if (allMatched && done + 1 == files.Length) RemoveProof(tree.ToString()!, _password);
                        }, _documents.DeleteOriginal, op.Token);
                    return (File: updated, Key: key);
                }, op.Token);
                done++;
                RenameHistoryFile(disk.Id, saved.File, file.DisplayName, saved.Key);
            }
        }
        catch (OperationCanceledException) { issue = "已取消。"; }
        catch (Exception error) { issue = error.Message; }
        finally
        {
            _operation = null;
            if (!_destroyed && !_away && !_lockingVault)
            {
                await ChangeMode(true, _temporaryVault, force: true, prompt: false);
                if (!_destroyed && !_away) _status.Text = $"已修改 {done}/{files.Length} 项。请用对应的文件密码重新解锁。{issue}";
            }
        }
    }
}
