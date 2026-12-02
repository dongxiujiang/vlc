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
            if (VisibleOriginals().Length == 0)
            {
                _status.Text = "当前列表没有可加密的普通文件。可更换读取目录、打开文件或清除搜索。";
                return;
            }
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
        _status.Text = "勾选普通文件或点「全选」，然后点下方的「确认」。";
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
        catch (OperationCanceledException) when (op.IsCancellationRequested) { }
        finally { _operation = null; }
    }

    private const int PickOutput = 104;
    private MediaSource[] _choosingOutput = [];
    private char[] _draftPassword = [];
    private bool _passwordOutput, _deleteOutput;
    private int _outputWorkers;
    private static int DeviceWorkerLimit => Math.Max(1, Java.Lang.Runtime.GetRuntime()!.AvailableProcessors());

    private void ChooseOutput(MediaSource[] files, bool deleteOriginal, int workers)
    {
        _choosingOutput = files; _deleteOutput = deleteOriginal; _outputWorkers = workers;
        var intent = new Intent(Intent.ActionOpenDocumentTree);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
        if (_preferences.LastFolder is { } folder)
            intent.PutExtra(DocumentsContract.ExtraInitialUri, Uri.Parse(folder));
        StartActivityForResult(intent, PickOutput);
    }

    private void AskEncryptionPassword(MediaSource[] files, Uri? output = null, bool usePassword = false, bool deleteOriginal = true, int workers = 0)
    {
        if (output is null && _preferences.EncryptionOutputFolder is null && !_preferences.ChoseEncryptionDestination)
        {
            new AlertDialog.Builder(this)!.SetTitle("加密文件保存到哪里？")!
                .SetItems(new[] { "选择独立加密输出目录", "保存在源文件旁" }, (_, e) =>
                {
                    if (e.Which == 0) { _passwordOutput = usePassword; ChooseOutput(files, deleteOriginal, workers); }
                    else { SaveOutput(null); AskEncryptionPassword(files, null, usePassword, deleteOriginal, workers); }
                })!.SetNegativeButton("取消", (_, _) => { })!.ShowSecure();
            return;
        }
        if (output is null && _preferences.EncryptionOutputFolder is { } saved && Uri.Parse(saved) is { } tree)
            output = DocumentsContract.BuildDocumentUriUsingTree(tree, DocumentsContract.GetTreeDocumentId(tree));
        if (files.Any(s => s.IsEncrypted)) { _status.Text = "请选择尚未加密的音视频文件。"; return; }
        // A single-document grant cannot authorize writing to its siblings.
        if (output is null && files.Any(s => s.ParentId is null))
        {
            _status.Text = "请选择保存加密副本的文件夹。";
            _passwordOutput = usePassword; ChooseOutput(files, deleteOriginal, workers);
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
            panel.AddView(Label($"预计生成 {Android.Text.Format.Formatter.FormatFileSize(this, bytes)} 密文。", 13));
        }
        if (files.Length > 1)
        {
            var count = Math.Min(DeviceWorkerLimit, files.Length);
            var picker = new Spinner(this) { ContentDescription = "同时处理文件数" };
            var choices = Enumerable.Range(1, count).Select(n => $"同时处理 {n} 个文件")
                .Prepend($"自动（性能优先，最多同时处理 {count} 个文件）").ToArray();
            var adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, choices);
            adapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
            picker.Adapter = adapter;
            workers = Math.Clamp(workers, 0, count);
            picker.SetSelection(workers);
            picker.ItemSelected += (_, e) => workers = e.Position;
            panel.AddView(picker);
        }
        var scroll = new ScrollView(this); scroll.AddView(panel);
        var remove = new CheckBox(this) { Text = "逐个校验成功后删除对应源文件", Checked = deleteOriginal };
        panel.AddView(remove);
        if (!usePassword && ActiveBinding is { } binding)
        {
            var manual = Button("改用文件密码", () => { });
            panel.AddView(manual);
            var biometricDialog = new AlertDialog.Builder(this)!.SetTitle("加密文件")!.SetView(scroll)!
                .SetNegativeButton("取消", (_, _) => { })!
                .SetNeutralButton("更改目录", (_, _) => { _passwordOutput = false; ChooseOutput(files, remove.Checked, workers); })!
                .SetPositiveButton("指纹确认加密", async (_, _) =>
                {
                    int visit = _visit;
                    var secret = await ReadFingerprint(binding);
                    if (_destroyed || _away || visit != _visit) { if (secret is not null) Array.Clear(secret); return; }
                    if (secret is null) { AskEncryptionPassword(files, output, true, remove.Checked, workers); return; }
                    await EncryptConfirmed(files, output, secret, remove.Checked, workers);
                })!.CreateSecure();
            manual.Click += (_, _) => { biometricDialog.Dismiss(); AskEncryptionPassword(files, output, true, remove.Checked, workers); };
            biometricDialog.Show();
            return;
        }
        var password = new EditText(this) { Hint = "设置文件密码（至少 8 个字符）", InputType = InputTypes.ClassText | InputTypes.TextVariationPassword, ImportantForAutofill = Android.Views.ImportantForAutofill.NoExcludeDescendants };
        password.SetSingleLine(true); password.Text = new string(_draftPassword); Array.Clear(_draftPassword); _draftPassword = []; panel.AddView(password);
        var repeat = new EditText(this) { Hint = "再次输入密码以确认删除源文件", InputType = password.InputType, ImportantForAutofill = password.ImportantForAutofill };
        repeat.SetSingleLine(true); panel.AddView(repeat);
        var dialog = new AlertDialog.Builder(this)!.SetTitle("加密文件")!.SetView(scroll)!
            .SetNegativeButton("取消", (_, _) => { })!
            .SetNeutralButton("更改目录", (_, _) =>
            {
                Array.Clear(_draftPassword); _draftPassword = (password.Text ?? "").ToCharArray();
                password.Text = ""; _passwordOutput = true; ChooseOutput(files, remove.Checked, workers);
            })!
            .SetPositiveButton("确认加密", async (_, _) =>
            {
                var secret = (password.Text ?? "").ToCharArray();
                password.Text = "";
                await EncryptConfirmed(files, output, secret, remove.Checked, workers);
            })!.CreateSecure();
        dialog.Show();
        var confirm = dialog.GetButton((int)DialogButtonType.Positive)!;
        void CheckPassword()
        {
            repeat.Visibility = remove.Checked ? ViewStates.Visible : ViewStates.Gone;
            bool mismatch = remove.Checked && !string.Equals(password.Text, repeat.Text, StringComparison.Ordinal);
            repeat.Error = mismatch && !string.IsNullOrEmpty(repeat.Text) ? "两次密码不一致" : null;
            confirm.Enabled = (password.Text?.Length ?? 0) >= 8 && !mismatch;
        }
        password.TextChanged += (_, _) => CheckPassword();
        repeat.TextChanged += (_, _) => CheckPassword();
        remove.CheckedChange += (_, _) => CheckPassword();
        dialog.DismissEvent += (_, _) => { password.Text = ""; repeat.Text = ""; };
        CheckPassword();
    }

    private async Task EncryptConfirmed(MediaSource[] files, Uri? output, char[] secret, bool deleteOriginal, int workers)
    {
        EndSelection();
        try { await EncryptFiles(files, output, secret, deleteOriginal, workers); }
        catch (OperationCanceledException) { if (!_destroyed) _status.Text = "已取消，已完成的文件已保留。"; }
        catch (Exception error) { if (!_destroyed) Error(error); }
        finally { Array.Clear(secret); }
    }

    private async Task EncryptFiles(MediaSource[] files, Uri? output, char[] secret, bool deleteOriginal, int workers)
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
        string? completedTree = null;
        var active = new SortedDictionary<int, (bool Verify, int Percent)>();
        Uri Destination(MediaSource source) => output ?? Uri.Parse(source.ParentId!)!;

        void UpdateProgress()
        {
            if (_destroyed || _operation != op || active.Count == 0) return;
            int finished = attempted - active.Count;
            int progress = active.Values.Sum(p => deleteOriginal ? (p.Verify ? 50 : 0) + p.Percent / 2 : p.Percent);
            _progress.Progress = (int)((100L * finished + progress) / files.Length);
            _status.Text = $"处理中 {active.Count} 个 · 已结束 {finished}/{files.Length}　" +
                string.Join("　", active.Select(p => $"#{p.Key + 1} {(p.Value.Verify ? "校验" : "加密")}{p.Value.Percent}%"));
        }

        async Task<bool> ProcessFile(int index)
        {
            var file = files[index];
            var dest = Destination(file);
            attempted++;
            active.Add(index, (false, 0));
            UpdateProgress();
            IProgress<EncryptionProgress> Report(bool verify) => new Progress<EncryptionProgress>(p =>
            {
                if (!active.TryGetValue(index, out var previous) || (previous.Verify && !verify)) return;
                active[index] = (verify, p.TotalBytes == 0 ? 100 : (int)(100d * p.CompletedBytes / p.TotalBytes));
                UpdateProgress();
            });
            var writeProgress = Report(false);
            var verifyProgress = Report(true);
            MediaSource? saved = null;
            bool removed = false;
            try
            {
                await Task.Run(() =>
                {
                    saved = _documents.WriteEncrypted(file, dest, secret, writeProgress, op.Token);
                    _originalNames.Remember(saved.Fingerprint(), file.DisplayName);
                    if (!deleteOriginal) return;
                    verifyProgress.Report(new(0, file.Size));
                    BatchEncryptor.VerifyAndDeleteOriginal(file, saved, secret, _documents.DeleteOriginal, op.Token, verifyProgress);
                    removed = true;
                }, op.Token);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Java.Lang.SecurityException
                or Java.IO.IOException or ArgumentException or System.Security.Cryptography.CryptographicException or Java.Lang.RuntimeException or InvalidDataException)
            {
                failed++;
                firstError ??= $"{file.DisplayName}：{e.Message}";
                return e is not (IOException or Java.IO.IOException);
            }
            finally
            {
                active.Remove(index);
                if (saved is not null) { completedTree ??= GrantFor(saved.Id); done++; }
                if (removed)
                {
                    deleted++;
                    _adapter.Items.RemoveAll(item => item.Id == file.Id);
                    if (!_destroyed)
                    {
                        _adapter.NotifyDataSetChanged();
                        if (_currentSource?.Id == file.Id) await Stop();
                    }
                }
                UpdateProgress();
            }
        }

        try
        {
            _progress.Progress = 0;
            int limit = Math.Clamp(workers == 0 ? DeviceWorkerLimit : workers, 1, Math.Min(DeviceWorkerLimit, files.Length));
            await FileBatchScheduler.RunAsync(files, limit, file => DocumentAccess.AvailableBytes(Destination(file)), ProcessFile, op.Token);
            op.Token.ThrowIfCancellationRequested();
            if (_destroyed) return;
            _status.Text = $"共 {files.Length} 项，已保存 {done} 份加密副本。" + (deleteOriginal ? $"已删除 {deleted} 个源文件。" : "") + (failed == 0 ? "点「查看刚加密的文件」打开输出目录。" : $"{failed} 项失败，{files.Length - attempted} 项未处理。{firstError}");
        }
        catch (OperationCanceledException) when (op.IsCancellationRequested)
        {
            if (!_destroyed) _status.Text = $"已取消。已保存 {done}/{files.Length} 份密文，已删除 {deleted} 个校验通过的源文件。";
        }
        finally
        {
            _encryptingBatch = false;
            if (!_destroyed)
            {
                Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
                if (completedTree is not null)
                {
                    _recentVault = completedTree;
                    try { await Task.Run(() => RememberProof(completedTree, secret)); }
                    catch (Exception) { _status.Text = "密文已保存。首次查看时请选择其中一份 .dx 验证。"; }
                    _recentButton.Visibility = ViewStates.Visible;
                }
                _progress.Visibility = Android.Views.ViewStates.Gone;
                _import.Enabled = true;
            }
            _operation = null;
        }
    }

    private async Task RevealEncrypted(CancellationToken token)
    {
        var files = _encryptedFiles.Values.ToArray();
        var secret = _password;
        var (matches, authFailed, invalid, unreadable) = await Task.Run(() =>
        {
            var matched = new bool[files.Length];
            int auth = 0, format = 0, read = 0;
            var options = new ParallelOptions { MaxDegreeOfParallelism = DeviceWorkerLimit, CancellationToken = token };
            Parallel.For(0, files.Length, options, i =>
            {
                try
                {
                    using var stream = files[i].Open();
                    EncryptedMediaStream.AuthenticateHeader(stream, secret);
                    matched[i] = true;
                    try
                    {
                        if (_originalNames.Read(files[i].Fingerprint()) is string title)
                            files[i] = files[i] with { DisplayName = title };
                    }
                    catch (Exception e) when (e is IOException or Java.Security.GeneralSecurityException or UnauthorizedAccessException)
                    { /* A missing local title must not prevent authenticated playback. */ }
                }
                catch (System.Security.Cryptography.CryptographicException) { Interlocked.Increment(ref auth); }
                catch (Exception e) when (e is InvalidDataException or EndOfStreamException or OverflowException) { Interlocked.Increment(ref format); }
                catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException
                    or Java.IO.IOException or Java.Lang.RuntimeException) { Interlocked.Increment(ref read); }

            });
            return (files.Where((_, i) => matched[i]).ToList(), auth, format, read);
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
