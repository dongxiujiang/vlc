using Android.App;
using Android.Widget;
using VaultMedia.Library;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private OriginalNames _originalNames = null!;
    private Android.Net.Uri? _scannedTree;
    private Button _allFiles = null!, _randomNames = null!;

    private MediaSource[] VisibleOriginals() =>
        Enumerable.Range(0, _adapter.Count).Select(i => _adapter[i]).Where(s => !s.IsEncrypted).ToArray();

    private void ToggleAll()
    {
        if (!_selecting || _operation is not null) return;
        var ids = VisibleOriginals().Select(s => s.Id).ToArray();
        if (ids.All(_selected.Contains)) _selected.ExceptWith(ids);
        else _selected.UnionWith(ids);
        _adapter.NotifyDataSetChanged();
    }

    private async void ConfirmRandomNames()
    {
        if (_operation is not null || _scannedTree is not { } tree || !_adapter.Items.Any(s => s.IsEncrypted)) return;
        MediaSource[] files;
        using var scan = new CancellationTokenSource();
        _operation = scan;
        try { files = await Task.Run(() => _documents.ScanTree(tree, true, scan.Token).Where(s => s.IsEncrypted).ToArray(), scan.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { Error(e); return; }
        finally { _operation = null; }
        if (_destroyed || scan.IsCancellationRequested || files.Length == 0) return;
        new AlertDialog.Builder(this)!.SetTitle("批量随机命名")!
            .SetMessage($"为当前文件夹及子目录中的全部 {files.Length} 个加密文件更改磁盘名称，包括其他密码的文件。原名加密保存在本机，清除应用数据、卸载或换机后只能看到随机名。")!
            .SetNegativeButton("取消", (_, _) => { })!
            .SetPositiveButton("随机命名", async (_, _) => await RandomizeNames(files))!.ShowSecure();
    }

    private async Task RandomizeNames(MediaSource[] files)
    {
        if (_operation is not null) return;
        using var op = new CancellationTokenSource();
        _operation = op;
        int renamed = 0, skipped = 0, failed = 0;
        string? firstError = null;
        try
        {
            CancelPreviews();
            await Task.WhenAll(_pending.ToArray());
            if (_currentSource?.IsEncrypted == true) await Stop();
            foreach (var file in files)
            {
                if (op.IsCancellationRequested) break;
                try
                {
                    var result = await Task.Run(() =>
                    {
                        var id = file.Fingerprint();
                        var stem = Path.GetFileNameWithoutExtension(file.DisplayName);
                        bool isAlias = stem.StartsWith("vm-", StringComparison.Ordinal) && Guid.TryParseExact(stem[3..], "N", out _);
                        if (isAlias && _originalNames.Read(id) is not null) return (File: file, Title: "");
                        var title = _originalNames.Remember(id, string.IsNullOrWhiteSpace(stem) ? file.DisplayName : stem);
                        var updated = _documents.RenameEncrypted(file, $"vm-{Guid.NewGuid():N}.dx");
                        return (File: updated, Title: title);
                    });
                    if (ReferenceEquals(result.File, file)) { skipped++; continue; }
                    _encryptedFiles.Remove(file.Id);
                    _encryptedFiles[result.File.Id] = result.File;
                    int failedIndex = _failedFiles.FindIndex(f => f.File.Id == file.Id);
                    if (failedIndex >= 0) _failedFiles[failedIndex] = _failedFiles[failedIndex] with { File = result.File };
                    var index = _adapter.Items.FindIndex(s => s.Id == file.Id);
                    if (index >= 0) _adapter.Items[index] = result.File with { DisplayName = result.Title };
                    RenameHistoryFile(file.Id, result.File, result.Title);
                    renamed++;
                }
                catch (Exception e) { failed++; firstError ??= e.Message; }
                if (!_destroyed) _status.Text = $"随机命名 {renamed + skipped + failed}/{files.Length}";
            }
        }
        catch (Exception e) { firstError ??= e.Message; }
        finally
        {
            _operation = null;
            if (!_destroyed)
            {
                _adapter.NotifyDataSetChanged();
                _status.Text = (op.IsCancellationRequested ? "已取消。" : "") +
                    $"已改名 {renamed} 项，已是随机名 {skipped} 项，失败 {failed} 项。" + firstError;
            }
        }
    }
}
