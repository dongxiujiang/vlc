using Android.App;
using Android.Content;
using Android.Provider;
using VaultMedia.Library;
using Uri = Android.Net.Uri;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private const int PickDefaultOutput = 105;

    private void OutputOptions()
    {
        if (_operation is not null) return;
        var saved = _preferences.EncryptionOutputFolder;
        string location = _vaultMode && !_authenticated && saved is not null ? "已设置独立目录" : saved is null ? "各源文件所在目录" : DocumentsContract.GetTreeDocumentId(Uri.Parse(saved)) ?? saved;
        new AlertDialog.Builder(this)!.SetTitle("加密输出目录")!.SetMessage($"当前保存到：{location}")!
            .SetNegativeButton("取消", (_, _) => { })!
            .SetNeutralButton("使用源目录", (_, _) => SaveOutput(null))!
            .SetPositiveButton("选择目录", (_, _) => Pick(PickDefaultOutput))!.ShowSecure();
    }

    private void SaveOutput(string? uri)
    {
        var previous = _preferences.EncryptionOutputFolder;
        var updated = _preferences with { EncryptionOutputFolder = uri, ChoseEncryptionDestination = true };
        if (uri is not null) updated = updated.RememberEncryptionFolder(uri, StringComparison.Ordinal);
        updated.Save(SettingsPath); _preferences = updated;
        ReleaseUnusedFolder(previous);
        if (_vaultMode) _ = ChangeMode(true, null, force: true, prompt: false);
        _status.Text = uri is null ? "加密文件将保存到各源文件所在目录。" : "已保存加密输出目录。";
    }

    private void RecordEncryptionFolder(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return;
        var updated = _preferences.RememberEncryptionFolder(uri, StringComparison.Ordinal);
        if (updated == _preferences) return;
        updated.Save(SettingsPath);
        _preferences = updated;
    }

    private void ReleaseUnusedFolder(string? old)
    {
        if (old is null || old == KeyFolder || old == _preferences.LastFolder || old == _preferences.EncryptionOutputFolder
            || _preferences.RecentEncryptionFolders.Contains(old, StringComparer.Ordinal)
            || _history.Any(h => h.Grant == old)) return;
        try { ContentResolver!.ReleasePersistableUriPermission(Uri.Parse(old)!, ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission); }
        catch (Java.Lang.SecurityException) { }
    }

    private void FileActions(MediaSource file)
    {
        if (_operation is not null) return;
        if (_selecting) { ToggleSelected(file); return; }
        if (!file.IsEncrypted) { StartSelection([file]); return; }
        new AlertDialog.Builder(this)!.SetTitle(file.DisplayName)!
            .SetItems(new[] { "播放", "导出密文副本", "删除文件" }, (_, e) =>
            {
                if (e.Which == 0) _ = Play(file);
                else if (e.Which == 1) BeginExport(file);
                else ConfirmDelete(file);
            })!.SetNegativeButton("取消", (_, _) => { })!.ShowSecure();
    }

    private void ConfirmDelete(MediaSource file)
    {
        if (_operation is not null || !_adapter.Items.Any(s => s.Id == file.Id)) return;
        string diskName = _encryptedFiles.GetValueOrDefault(file.Id)?.DisplayName ?? file.DisplayName;
        string names = diskName == file.DisplayName ? file.DisplayName : $"{file.DisplayName}\n磁盘文件：{diskName}";
        new AlertDialog.Builder(this)!.SetTitle("删除文件？")!
            .SetMessage($"将从存储中删除以下文件：\n{names}")!
            .SetNegativeButton("取消", (_, _) => _adapter.CloseDelete())!
            .SetPositiveButton("删除", async (_, _) => await DeleteFile(file))!.ShowSecure();
    }

    private async Task DeleteFile(MediaSource file)
    {
        if (_operation is not null) return;
        using var op = new CancellationTokenSource(); _operation = op;
        try
        {
            CancelPreviews();
            await Task.WhenAll(_pending.ToArray());
            if (_currentSource?.Id == file.Id) await Stop();
            op.Token.ThrowIfCancellationRequested();
            await Task.Run(() =>
            {
                if (Uri.Parse(file.Id)?.Scheme == "content") _documents.DeleteOriginal(file);
                else
                {
                    var root = Path.GetFullPath(Path.Combine(DataPath, "media")) + Path.DirectorySeparatorChar;
                    var path = Path.GetFullPath(file.Id);
                    if (!path.StartsWith(root, StringComparison.Ordinal)) throw new IOException("没有此文件的删除权限。");
                    File.Delete(path);
                }
            }, op.Token);
            _adapter.Items.RemoveAll(s => s.Id == file.Id);
            _encryptedFiles.Remove(file.Id); _selected.Remove(file.Id);
            ForgetHistoryFile(file.Id);
            if (!_destroyed)
            {
                _status.Text = $"已删除 {file.DisplayName}";
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_destroyed) _status.Text = $"删除失败：{error.Message}"; }
        finally { _operation = null; if (!_destroyed) _adapter.NotifyDataSetChanged(); }
    }
}
