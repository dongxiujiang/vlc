using Android.App;
using Android.Content;
using Android.Provider;
using Android.Views;
using Android.Widget;
using System.Security.Cryptography;
using System.Text;
using VaultMedia.Core;
using VaultMedia.Library;
using Uri = Android.Net.Uri;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private const int PickVaultTree = 106, PickProof = 107;
    private bool _vaultMode, _authenticated;
    private string? _temporaryVault, _recentVault;
    private MediaSource? _proofFile;
    private TextView _folderLabel = null!;
    private Button _recentButton = null!;
    private Button _folderOptions = null!, _mainAction = null!, _sourceTab = null!, _vaultTab = null!, _openFile = null!;
    private EditText _search = null!;
    private string? VaultTree => _temporaryVault ?? _preferences.EncryptionOutputFolder ?? _preferences.LastFolder;

    private void UpdateBottomActions(int visibleOriginals)
    {
        var browsing = _selecting ? ViewStates.Gone : ViewStates.Visible;
        var selecting = _selecting ? ViewStates.Visible : ViewStates.Gone;
        _sourceTab.Visibility = _vaultTab.Visibility = _historyTab.Visibility = browsing;
        _cancelSelection.Visibility = _allFiles.Visibility = selecting;
        _allFiles.Enabled = visibleOriginals > 0;
        _mainAction.Enabled = !_encryptingBatch && (!_selecting || _selected.Count > 0);
        _mainAction.Alpha = _mainAction.Enabled ? 1f : 0.45f;
    }

    private void UpdateModeUi()
    {
        _recentButton.Visibility = !_playerExpanded && !_vaultMode && _recentVault is not null ? ViewStates.Visible : ViewStates.Gone;
        _sourceTab.Selected = !_vaultMode; _vaultTab.Selected = _vaultMode;
        _sourceTab.SetTextColor(_vaultMode ? Muted : AccentText); _vaultTab.SetTextColor(_vaultMode ? AccentText : Muted);
        _openFile.Visibility = _vaultMode ? ViewStates.Gone : ViewStates.Visible;
        _folderOptions.Text = _vaultMode ? "目录选项" : "更改";
        var folder = _vaultMode ? VaultTree : _preferences.LastFolder;
        string path = folder is null ? "未选择" : _vaultMode && !_authenticated ? "已锁定" : DocumentsContract.GetTreeDocumentId(Uri.Parse(folder)) ?? folder;
        _folderLabel.Text = (_vaultMode ? "密文目录 · " : "读取目录 · ") + path;
        _folderLabel.ContentDescription = _folderLabel.Text;
        _mainAction.Text = _vaultMode ? (folder is null ? "选择目录" : _authenticated ? "重新锁定" : "解锁") : _selecting ? $"加密 ({_selected.Count})" : NeedsSourceFolder ? "选择目录" : "多选加密";
        if (_search.Parent is View searchRow) searchRow.Visibility = _vaultMode && !_authenticated ? ViewStates.Gone : ViewStates.Visible;
        _list.Visibility = _libraryCount.Visibility = _checkLibraryOnReturn || (_vaultMode && !_authenticated) ? ViewStates.Gone : ViewStates.Visible;
        bool filtered = _adapter.Items.Count > 0 && _adapter.Count == 0;
        _emptyTitle.Text = filtered ? "没有匹配的文件" : folder is null ? "先选择文件夹" :
            _vaultMode ? (_authenticated ? "没有可预览的文件" : "密文目录已锁定") : "目录中没有可加密的媒体";
        _emptyDetail.Text = filtered ? "可以清除搜索，查看当前列表。" :
            _vaultMode ? (folder is null ? "选择保存 .dx 密文的目录，验证后即可查看。" : "使用已绑定的指纹解锁。重装后可从右上角锁图标导入密钥。") :
            "从读取目录加载普通音视频。";
        _emptyPick.Text = filtered ? "清除搜索" : _vaultMode ? (folder is null ? "选择密文目录" : !_authenticated ? "解锁目录" : _failedFiles.Count > 0 ? "查看未解锁文件" : "目录选项") : "选择读取目录";
    }

    private void EmptyLibraryAction()
    {
        if (_operation is not null || _lockingVault) return;
        if (_adapter.Items.Count > 0 && _adapter.Count == 0) { _search.Text = ""; return; }
        if (_vaultMode && _authenticated) { if (_failedFiles.Count > 0) ShowFailedFiles(); else DirectoryOptions(); return; }
        if (!_vaultMode) Pick(PickTree);
        else if (VaultTree is null) Pick(PickVaultTree);
        else _ = LibraryAction();
    }

    private void DirectoryOptions()
    {
        if (_operation is not null) return;
        if (!_vaultMode) { Pick(PickTree); return; }
        var options = new List<string> { "设置默认加密输出目录", "最近加密路径", "临时打开其他密文目录", "返回默认目录", "验证已有 .dx 文件", "手动选择 .dx 检查密钥" };
        if (_authenticated) options.Add("完整校验密文内容");
        if (_authenticated && _scannedTree is not null && _adapter.Items.Any(f => f.IsEncrypted)) options.Add("为已解锁文件更换密钥");
        new AlertDialog.Builder(this)!.SetTitle("密文目录")!
            .SetItems(options.ToArray(), async (_, e) =>
            {
                if (e.Which == 0) OutputOptions();
                else if (e.Which == 1) ShowRecentEncryptionFolders();
                else if (e.Which == 2) Pick(PickVaultTree);
                else if (e.Which == 3) await ChangeMode(true, null, force: true);
                else if (VaultTree is null) Pick(PickVaultTree);
                else if (e.Which == 4) Pick(PickProof);
                else if (e.Which == 5) Pick(PickInspect);
                else if (e.Which == 6) await CheckPayloads();
                else ChooseFilesToRekey();
            })!.SetNegativeButton("取消", (_, _) => { })!.ShowSecure();
    }

    private void ShowRecentEncryptionFolders()
    {
        if (_operation is not null) return;
        var folders = _preferences.RecentEncryptionFolders ?? [];
        if (folders.Length == 0)
        {
            _status.Text = "暂无已记录的加密路径。";
            return;
        }
        bool hideNames = _vaultMode && !_authenticated;
        var labels = folders.Select((uri, idx) =>
        {
            bool isDefault = string.Equals(uri, _preferences.EncryptionOutputFolder, StringComparison.Ordinal);
            bool isCurrent = string.Equals(uri, VaultTree, StringComparison.Ordinal);
            string tag = isDefault ? "（默认输出）" : isCurrent ? "（当前）" : "";
            if (hideNames) return $"加密路径 {idx + 1}{tag}";
            string name = DocumentsContract.GetTreeDocumentId(Uri.Parse(uri)) ?? uri;
            return $"{name}{tag}";
        }).ToArray();
        new AlertDialog.Builder(this)!.SetTitle("最近加密路径")!
            .SetItems(labels, async (_, e) =>
            {
                var target = folders[e.Which];
                var temporary = string.Equals(target, _preferences.EncryptionOutputFolder, StringComparison.Ordinal) ? null : target;
                await ChangeMode(true, temporary, force: true);
            })!.SetNegativeButton("取消", (_, _) => { })!.ShowSecure();
    }

    private async Task ChangeMode(bool vault, string? temporary = null, bool force = false, bool prompt = true)
    {
        if (_operation is not null) return;
        if (!force && _vaultMode == vault)
        {
            if (!vault || _authenticated) await CheckCurrentLibrary();
            return;
        }
        using (var op = new CancellationTokenSource())
        {
            _operation = op;
            try
            {
                if (_selecting) EndSelection();
                _authenticated = false; _proofFile = null; _inspectionUris = null;
                _vaultMode = vault; _temporaryVault = temporary; _scannedTree = null;
                _adapter.Items.Clear(); _encryptedFiles.Clear(); _search.Text = "";
                _status.Text = vault ? "解锁后读取目录。" : "点按预览，长按多选。";
                _adapter.NotifyDataSetChanged();
                await ClearUnlock();
                if (_destroyed) return;
                _preferences = _preferences with { BrowseCiphertext = vault }; _preferences.Save(SettingsPath);
                _status.Text = vault ? "解锁后读取目录。" : "点按预览，长按多选。";
                RefreshLibrary(); UpdatePresentation();
            }
            finally { _operation = null; }
        }
        if (!vault && _preferences.LastFolder is { } source) await ScanFolder(Uri.Parse(source)!, false);
        else if (!vault && prompt) Pick(PickTree);
        else if (vault && prompt && VaultTree is not null && ActiveBinding is not null)
        {
            // The folder picker can return before the activity regains focus.
            _promptOnReturn = true;
            PromptAfterReturn();
        }
    }

    private bool NeedsSourceFolder => !_selecting && _preferences.LastFolder is null && _adapter.Items.Count == 0;

    private async Task LibraryAction()
    {
        if (_operation is not null) return;
        if (!_vaultMode) { if (NeedsSourceFolder) Pick(PickTree); else SelectForEncryption(); return; }
        if (VaultTree is null) { Pick(PickVaultTree); return; }
        if (_authenticated)
        {
            await ChangeMode(true, _temporaryVault, force: true, prompt: false);
            _status.Text = "已锁定。再次查看时请解锁。";
        }
        else await UnlockVisibleFiles();
    }

    private string ProofKey(string folder) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("VaultMedia directory authentication v1 " + folder)));

    // A small authenticated container lets us check a password without listing the directory.
    // The verifier list is itself protected by the existing Android Keystore storage.
    private bool HasProof(string folder, char[] password)
    {
        string? records = _originalNames.Read(ProofKey(folder));
        foreach (string record in (records ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var stream = new MemoryStream(Convert.FromBase64String(record));
            try { EncryptedMediaStream.AuthenticateHeader(stream, password); return true; }
            catch (CryptographicException) { }
        }
        return false;
    }

    private void RememberProof(string folder, char[] password)
    {
        if (HasProof(folder, password)) return;
        string key = ProofKey(folder);
        using var sample = new MemoryStream();
        MediaEncryptor.EncryptTo(Stream.Null, 0, sample, password);
        string record = Convert.ToBase64String(sample.ToArray());
        string? previous = _originalNames.Read(key);
        _originalNames.Write(key, previous is null ? record : record + "\n" + previous, replace: true);
    }

    private void RemoveProof(string folder, char[] password)
    {
        string key = ProofKey(folder);
        string? records = _originalNames.Read(key);
        if (records is null) return;
        var retained = new List<string>();
        foreach (string record in records.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var stream = new MemoryStream(Convert.FromBase64String(record));
            try { EncryptedMediaStream.AuthenticateHeader(stream, password); }
            catch (CryptographicException) { retained.Add(record); }
        }
        _originalNames.Write(key, string.Join("\n", retained), replace: true);
    }

    private void SelectProof(Uri selected)
    {
        try
        {
            _inspectionUris = null;
            var tree = Uri.Parse(VaultTree!)!;
            if (tree.Authority != selected.Authority || !DocumentsContract.IsDocumentUri(this, selected))
                throw new IOException();
            var parent = DocumentsContract.BuildDocumentUriUsingTree(tree, DocumentsContract.GetTreeDocumentId(tree))!;
            var child = DocumentsContract.BuildDocumentUriUsingTree(tree, DocumentsContract.GetDocumentId(selected))!;
            if (OperatingSystem.IsAndroidVersionAtLeast(29) && !DocumentsContract.IsChildDocument(ContentResolver!, parent, child)) throw new IOException();
            var file = _documents.Media(child);
            if (!file.IsEncrypted) throw new IOException();
            _proofFile = file;
            _status.Text = "已选择验证文件。点解锁并验证指纹。";
        }
        catch (Exception) { _status.Text = "请选择当前密文目录中的 .dx 文件。"; }
    }

    private async Task<bool> VerifyDirectory(string folder, char[] password, CancellationToken token)
    {
        if (_proofFile is null && _restoredSample is { } sample)
        {
            _restoredSample = null;
            SelectProof(sample);
        }
        var proof = _proofFile;
        bool accepted = await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (proof is null) return HasProof(folder, password);
            using var stream = proof.Open();
            try { EncryptedMediaStream.AuthenticateHeader(stream, password); }
            catch (CryptographicException) { return false; }
            RememberProof(folder, password);
            return true;
        }, token);
        token.ThrowIfCancellationRequested();
        if (accepted) { _proofFile = null; return true; }
        _status.Text = "未解锁。请核对当前指纹绑定的密钥，首次读取旧目录可验证其中一份 .dx。";
        if (!_destroyed)
            new AlertDialog.Builder(this)!.SetTitle("验证密钥")!
                .SetMessage("请选择本目录中一份 .dx 验证。请使用对应的指纹绑定；重装后请先导入原 .dxkey。")!
                .SetNeutralButton("手动选文件检查", (_, _) => Pick(PickInspect))!
                .SetNegativeButton("取消", (_, _) => { })!.SetPositiveButton("选择验证文件", (_, _) => Pick(PickProof))!.ShowSecure();
        return false;
    }
}
