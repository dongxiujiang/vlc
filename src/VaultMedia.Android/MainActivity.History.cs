using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;
using Android.Text;
using Android.Widget;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VaultMedia.Library;
using Uri = Android.Net.Uri;

namespace VaultMedia.AndroidClient;

internal sealed record HistoryFile(string Key, string Id, string Title, string? Grant, bool Encrypted, long Size);

[JsonSerializable(typeof(List<HistoryFile>))]
internal partial class HistoryJson : JsonSerializerContext { }

public sealed partial class MainActivity
{
    private static readonly string HistoryIndex = Convert.ToHexString(SHA256.HashData("VaultMedia playback history v1"u8));
    private List<HistoryFile> _history = [];
    private ISharedPreferences _positions = null!;
    private string? _historyKey, _historyError;
    private long _nextHistorySave;

    private static string HistoryKey(MediaSource source) => source.IsEncrypted ? source.Fingerprint() :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"media:{source.Size}:{source.Id}")));

    private static string? GrantFor(string id)
    {
        if (Uri.Parse(id) is not { Scheme: "content" } uri) return null;
        return DocumentsContract.IsTreeUri(uri)
            ? DocumentsContract.BuildTreeDocumentUri(uri.Authority, DocumentsContract.GetTreeDocumentId(uri))?.ToString()
            : id;
    }

    private void LoadHistory()
    {
        _positions = GetSharedPreferences("playback-positions", FileCreationMode.Private)!;
        try
        {
            if (_originalNames.Read(HistoryIndex) is string json)
                _history = JsonSerializer.Deserialize(json, HistoryJson.Default.ListHistoryFile) ?? [];
        }
        catch (Exception e) { _historyError = e.Message; }
    }

    private void PersistHistory()
    {
        if (_historyError is not null) return;
        try { _originalNames.Write(HistoryIndex, JsonSerializer.Serialize(_history, HistoryJson.Default.ListHistoryFile), replace: true); }
        catch (Exception e) { _status.Text = $"播放历史保存失败：{e.Message}"; }
    }

    private long PositionFor(string key) => _positions.GetLong(key, 0);

    private void BeginHistory(string key, MediaSource source, long start)
    {
        if (_historyError is not null) return;
        _historyKey = key;
        _nextHistorySave = SystemClock.UptimeMillis() + 3000;
        var item = new HistoryFile(key, source.Id, source.DisplayName, GrantFor(source.Id), source.IsEncrypted, source.Size);
        if (_history.FirstOrDefault() != item)
        {
            var previous = _history.Find(h => h.Key == key);
            if (previous is not null) _history.Remove(previous);
            _history.Insert(0, item);
            if (previous?.Grant != item.Grant) ReleaseUnusedFolder(previous?.Grant);
            if (_history.Count > 100)
            {
                var oldest = _history[^1]; _history.RemoveAt(_history.Count - 1);
                _positions.Edit()!.Remove(oldest.Key)!.Apply();
                ReleaseUnusedFolder(oldest.Grant);
            }
            PersistHistory();
        }
        _positions.Edit()!.PutLong(key, start)!.Apply();
    }

    private void SavePosition()
    {
        if (_historyKey is not { } key || _playback is not { HasMedia: true } || _openingPlayback is not null) return;
        long position = AtEnd ? -1 : _playback.Player.Time;
        if ((AtEnd || position > 0) && PositionFor(key) != position)
            _positions.Edit()!.PutLong(key, position)!.Apply();
    }

    private void ForgetHistoryFile(string id)
    {
        var item = _history.Find(h => h.Id == id);
        if (item is null) return;
        _history.Remove(item); _positions.Edit()!.Remove(item.Key)!.Apply();
        PersistHistory(); ReleaseUnusedFolder(item.Grant);
    }

    private void RenameHistoryFile(string previous, MediaSource file, string title, string? newKey = null)
    {
        int i = _history.FindIndex(h => h.Id == previous);
        if (i < 0) return;
        string key = _history[i].Key;
        if (newKey is not null && key != newKey)
        {
            _positions.Edit()!.PutLong(newKey, PositionFor(key))!.Remove(key)!.Apply();
            key = newKey;
        }
        _history[i] = _history[i] with { Key = key, Id = file.Id, Title = title, Grant = GrantFor(file.Id) };
        PersistHistory();
    }

    private async void ShowHistory()
    {
        if (_operation is not null) return;
        SavePosition();
        var candidates = _history.Where(h => _vaultMode
            ? _authenticated && h.Encrypted && _adapter.Items.Any(f => f.Id == h.Id) : !h.Encrypted).ToArray();
        int visit = _visit;
        HistoryFile[] entries;
        using (var op = new CancellationTokenSource())
        {
            _operation = op;
            try
            {
                entries = await Task.Run(() => candidates.Where(h =>
                {
                    op.Token.ThrowIfCancellationRequested();
                    return _documents.CanReadFile(h.Id);
                }).ToArray(), op.Token);
                op.Token.ThrowIfCancellationRequested();
                if (_away || _destroyed || visit != _visit) return;
            }
            catch (System.OperationCanceledException) { return; }
            catch (Exception error) { if (!_away && !_destroyed) Error(error); return; }
            finally { _operation = null; }
        }
        var dialog = new AlertDialog.Builder(this)!.SetTitle("播放历史")!.SetNegativeButton("关闭", (_, _) => { })!;
        if (_historyError is not null) dialog.SetMessage("无法读取本机播放历史：" + _historyError);
        else if (entries.Length == 0) dialog.SetMessage("没有可访问的播放记录。");
        else
        {
            var labels = entries.Select(h =>
            {
                string title = h.Encrypted ? _adapter.Items.FirstOrDefault(s => s.IsEncrypted && s.Id == h.Id)?.DisplayName ?? "加密媒体（点按解锁）" : h.Title;
                long at = PositionFor(h.Key);
                return title + "\n" + (at < 0 ? "已播完 · 从头播放" : at == 0 ? "从头播放" : $"从 {Format(at)} 继续");
            }).ToArray();
            dialog.SetItems(labels, async (_, e) => await OpenHistory(entries[e.Which]));
        }
        if (_historyError is null && candidates.Length > 0)
        {
            dialog.SetNeutralButton("清空历史", (_, _) => new AlertDialog.Builder(this)!.SetTitle("清空播放历史和续播位置？")!
                .SetNegativeButton("取消", (_, _) => { })!.SetPositiveButton("清空", (_, _) =>
                {
                    var grants = _history.Select(h => h.Grant).Distinct().ToArray();
                    _historyKey = null; _history.Clear(); _positions.Edit()!.Clear()!.Apply(); PersistHistory();
                    foreach (var grant in grants) ReleaseUnusedFolder(grant);
                })!.ShowSecure());
        }
        dialog.ShowSecure();
    }

    private async Task OpenHistory(HistoryFile entry)
    {
        if (_operation is not null || (entry.Encrypted && (!_authenticated || _away || _lockingVault))) return;
        int visit = _visit;
        try
        {
            var visible = _adapter.Items.FirstOrDefault(f => f.Id == entry.Id);
            var source = Uri.Parse(entry.Id) is { Scheme: "content" } uri ? _documents.Media(uri) : MediaSource.FromPath(entry.Id) with { IsEncrypted = entry.Encrypted };
            if (HistoryKey(source) != entry.Key) { _status.Text = "历史记录对应的文件已更换，请从媒体库重新打开。"; return; }
            if (visible is not null) { await Play(visible); return; }
            Add([source]);
            if (!source.IsEncrypted) { await Play(source); return; }
            if (_password.Length > 0) await UnlockCurrentSelection();
            if (_adapter.Items.Any(f => f.Id == entry.Id)) { await Play(source); return; }
            if (ActiveBinding is { } binding && await ReadFingerprint(binding) is { } secret)
            {
                await Unlock(secret);
                if (_adapter.Items.Any(f => f.Id == entry.Id)) { await Play(source); return; }
            }
            if (!_destroyed && !_away && visit == _visit) _status.Text = "请从锁图标选择或恢复相应的指纹密钥。";
        }
        catch (Exception) { if (!_destroyed) _status.Text = "无法打开历史文件，请检查文件是否还在，或重新选择读取目录授权。"; }
    }
}
