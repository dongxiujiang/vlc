using Android.Content;
using Android.Provider;
using Microsoft.Win32.SafeHandles;
using VaultMedia.Library;
using VaultMedia.Core;
using Uri = Android.Net.Uri;
namespace VaultMedia.AndroidClient;

internal sealed class DocumentAccess(ContentResolver resolver)
{
    private readonly object _outputNames = new();
    public MediaSource Media(Uri uri)
    {
        var (name, size) = Describe(uri);
        return Source(uri, name, size, resolver.GetType(uri)) ?? throw new IOException($"不支持此文件：{name}。请选择音视频或 .dx 文件。");
    }
    // An index may still have a row after external deletion. Open and close the current
    // source without decoding or reading the video payload.
    public bool CanReadFile(string id)
    {
        try
        {
            if (Uri.Parse(id) is { Scheme: "content" } uri)
            {
                using var descriptor = resolver.OpenAssetFileDescriptor(uri, "r");
                return descriptor is not null;
            }
            using var stream = File.OpenRead(id);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or Java.IO.IOException or Java.Lang.RuntimeException) { return false; }
    }
    private MediaSource? Source(Uri uri, string name, long size, string? mime)
    {
        if (name.EndsWith(".vmedia", StringComparison.OrdinalIgnoreCase)) return null;
        bool encrypted = name.EndsWith(".dx", StringComparison.OrdinalIgnoreCase);
        if (!encrypted && mime?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true &&
            mime?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true &&
            Path.GetExtension(name).ToLowerInvariant() is not (".mp4" or ".m4v" or ".mkv" or ".mov" or ".avi" or ".webm" or ".mp3" or ".m4a" or ".flac" or ".wav" or ".aac" or ".ogg")) return null;
        return new(uri.ToString()!, name, size, () => OpenDocument(uri, encrypted)) { IsEncrypted = encrypted };
    }
    private Uri? DirectoryDocument(Uri tree)
    {
        var rootId = DocumentsContract.GetTreeDocumentId(tree);
        if (string.IsNullOrEmpty(rootId)) return null;
        var root = DocumentsContract.BuildDocumentUriUsingTree(tree, rootId)!;
        using var info = resolver.Query(root, new[] { DocumentsContract.Document.ColumnMimeType }, null, null, null);
        return info?.MoveToFirst() == true && info.GetString(0) == DocumentsContract.Document.MimeTypeDir ? root : null;
    }

    public Uri? PickerDirectory(string saved)
    {
        try
        {
            if (Uri.Parse(saved) is not { Scheme: "content" } tree || !DocumentsContract.IsTreeUri(tree)) return null;
            return DirectoryDocument(tree);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or Java.IO.IOException or Java.Lang.RuntimeException) { return null; }
    }
    public IEnumerable<MediaSource> ScanTree(Uri tree, bool recursive, CancellationToken token, bool? encrypted = null)
    {
        var pending = new Queue<string>(); var seen = new HashSet<string>();
        token.ThrowIfCancellationRequested();
        var root = DirectoryDocument(tree) ?? throw new IOException("所选文件夹已删除或暂时无法访问。");
        pending.Enqueue(DocumentsContract.GetDocumentId(root)!);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested(); var parent = pending.Dequeue(); if (!seen.Add(parent)) continue;
            var children = DocumentsContract.BuildChildDocumentsUriUsingTree(tree, parent)!;
            using var cursor = resolver.Query(children, new[] { DocumentsContract.Document.ColumnDocumentId, DocumentsContract.Document.ColumnDisplayName, DocumentsContract.Document.ColumnMimeType, DocumentsContract.Document.ColumnSize }, null, null, null);
            if (cursor is null) throw new IOException("文件夹暂时不可读取。");
            while (cursor.MoveToNext())
            {
                token.ThrowIfCancellationRequested(); var id = cursor.GetString(0)!; var name = cursor.GetString(1) ?? "media";
                if (cursor.GetString(2) == DocumentsContract.Document.MimeTypeDir) { if (recursive) pending.Enqueue(id); continue; }
                if (encrypted.HasValue && name.EndsWith(".dx", StringComparison.OrdinalIgnoreCase) != encrypted.Value) continue;
                var uri = DocumentsContract.BuildDocumentUriUsingTree(tree, id)!;
                var source = Source(uri, name, cursor.IsNull(3) ? -1 : cursor.GetLong(3), cursor.GetString(2));
                if (source is not null) yield return source with { ParentId = DocumentsContract.BuildDocumentUriUsingTree(tree, parent)!.ToString() };
            }
        }
    }
    public static long? AvailableBytes(Uri directory)
    {
        // Only the primary local volume can be mapped reliably from a tree URI.
        if (directory.Authority != "com.android.externalstorage.documents" ||
            DocumentsContract.GetDocumentId(directory)?.StartsWith("primary:", StringComparison.OrdinalIgnoreCase) != true)
            return null;
        if (Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath is not string path) return null;
        using var stats = new Android.OS.StatFs(path);
        return stats.AvailableBytes;
    }

    public MediaSource WriteEncrypted(MediaSource file, Uri directory, char[] password, IProgress<EncryptionProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long length = BatchEncryptor.GetSourceLength(file, token);
        long required = MediaEncryptor.GetEncryptedLength(length);
        if (AvailableBytes(directory) is long free && free < required)
            throw new IOException($"目标空间不足，本文件需要 {required / 1073741824d:F2} GiB，可用 {free / 1073741824d:F2} GiB。");
        var name = BatchEncryptor.EncryptedName(file.DisplayName);
        Uri Create(string displayName) => DocumentsContract.CreateDocument(resolver, directory, "application/octet-stream", displayName)
            ?? throw new IOException("无法在所选目录创建加密文件。");
        var output = Create($"vaultmedia-{Guid.NewGuid():N}.partial");
        try
        {
            using var info = resolver.Query(output, new[] { DocumentsContract.Document.ColumnFlags }, null, null, null);
            bool canRename = info?.MoveToFirst() == true && (info.GetLong(0) & (long)DocumentContractFlags.SupportsRename) != 0;
            if (!canRename)
            {
                if (!DocumentsContract.DeleteDocument(resolver, output)) throw new IOException("无法清理输出目录中的临时文件。");
                lock (_outputNames) output = Create(AvailableDocumentName(directory, name, token));
                if (!Describe(output).Name.EndsWith(".dx", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("目标目录无法创建 .dx 文件。");
            }
            using (var input = file.Open())
            {
                if (output.Authority == "com.android.externalstorage.documents")
                {
                    using var parcel = resolver.OpenFileDescriptor(output, "w") ?? throw new IOException("无法写入输出目录。");
                    using var target = OpenFileStream(parcel.FileDescriptor!, FileAccess.Write);
                    MediaEncryptor.EncryptTo(input, length, target, password, progress: progress, cancellationToken: token);
                }
                else
                {
                    using var target = resolver.OpenOutputStream(output, "w") ?? throw new IOException("无法写入输出目录。");
                    MediaEncryptor.EncryptTo(input, length, target, password, progress: progress, cancellationToken: token);
                }
            }
            token.ThrowIfCancellationRequested();
            string identity;
            using (var written = OpenDocument(output, true))
            {
                if (written.Length != required) throw new IOException("写入的密文长度异常，源文件已保留。");
                identity = MediaSource.Fingerprint(written);
            }
            if (canRename)
            {
                lock (_outputNames)
                    output = RenameVerified(directory, output, AvailableDocumentName(directory, name, token), identity, required);
            }
            var saved = Media(output);
            if (!saved.IsEncrypted) throw new IOException("目标目录未保留 .dx 后缀。");
            return saved with { ParentId = directory.ToString() };
        }
        catch
        {
            if (!DocumentsContract.DeleteDocument(resolver, output)) throw new IOException("未能清理未完成的输出，源文件已保留。");
            throw;
        }
    }
    public void DeleteOriginal(MediaSource original)
    {
        var uri = Uri.Parse(original.Id);
        if (uri?.Scheme != "content" || !DocumentsContract.DeleteDocument(resolver, uri))
            throw new IOException("存储服务未允许删除源文件。");
    }

    public MediaSource RenameEncrypted(MediaSource file, string newName)
    {
        if (!file.IsEncrypted || file.ParentId is null || Uri.Parse(file.Id) is not { Scheme: "content" } uri)
            throw new IOException("请通过「选择文件夹」授予此目录写入权限。");
        var renamed = RenameVerified(Uri.Parse(file.ParentId)!, uri, newName, file.Fingerprint(), file.Size);
        return Media(renamed) with { ParentId = file.ParentId };
    }

    private Uri RenameVerified(Uri directory, Uri old, string name, string fingerprint, long size)
    {
        try
        {
            if (DocumentsContract.RenameDocument(resolver, old, name) is { } renamed) return renamed;
        }
        catch (Exception e) when (e is Java.Lang.RuntimeException or Java.IO.IOException or IOException)
        {
            // Some providers commit the rename, then fail while resolving the previous document ID.
            if (FindRenamed() is { } recovered) return recovered;
            throw;
        }
        return FindRenamed() ?? throw new IOException("存储服务未完成重命名。");

        Uri? FindRenamed()
        {
            var children = DocumentsContract.BuildChildDocumentsUriUsingTree(directory, DocumentsContract.GetDocumentId(directory)!)!;
            using var cursor = resolver.Query(children, new[] { DocumentsContract.Document.ColumnDocumentId, DocumentsContract.Document.ColumnDisplayName }, null, null, null);
            Uri? candidate = null;
            while (cursor?.MoveToNext() == true)
            {
                string id = cursor.GetString(0)!;
                string? currentName = cursor.GetString(1);
                if (id == DocumentsContract.GetDocumentId(old) && currentName != name) return null;
                if (currentName == name) candidate = DocumentsContract.BuildDocumentUriUsingTree(directory, id);
            }
            if (candidate is null) return null;
            using var stream = OpenDocument(candidate, true);
            return (size < 0 || stream.Length == size) && MediaSource.Fingerprint(stream) == fingerprint ? candidate : null;
        }
    }

    private string AvailableDocumentName(Uri directory, string name, CancellationToken token)
    {
        var children = DocumentsContract.BuildChildDocumentsUriUsingTree(directory, DocumentsContract.GetDocumentId(directory)!)!;
        using var cursor = resolver.Query(children, new[] { DocumentsContract.Document.ColumnDisplayName }, null, null, null)
            ?? throw new IOException("无法读取输出目录。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (cursor.MoveToNext())
        {
            token.ThrowIfCancellationRequested();
            if (cursor.GetString(0) is string child) names.Add(child);
        }
        string stem = Path.GetFileNameWithoutExtension(name), candidate = name;
        for (int suffix = 1; names.Contains(candidate); suffix++)
            candidate = $"{stem} ({suffix}).dx";
        return candidate;
    }
    private (string Name, long Size) Describe(Uri uri)
    {
        using var cursor = resolver.Query(uri, new[] { IOpenableColumns.DisplayName!, IOpenableColumns.Size! }, null, null, null);
        if (cursor?.MoveToFirst() != true) throw new IOException("无法读取所选文件的信息，请重新选择。");
        return (cursor.GetString(0) ?? "media", cursor.IsNull(1) ? -1 : cursor.GetLong(1));
    }
    private Stream OpenDocument(Uri uri, bool encrypted)
    {
        // Sliced assets must use the provider stream so their offsets are respected.
        using var asset = resolver.OpenAssetFileDescriptor(uri, "r") ?? throw new IOException("无法读取所选文件。");
        try
        {
            if (asset.StartOffset != 0 || (asset.DeclaredLength >= 0 && asset.DeclaredLength != asset.ParcelFileDescriptor?.StatSize))
                return !encrypted ? resolver.OpenInputStream(uri) ?? throw new IOException("无法打开媒体流。")
                    : throw new IOException("请将密文复制到本机文件夹后重新选择。");
            var file = OpenFileStream(asset.FileDescriptor!, FileAccess.Read);
            if (file.CanSeek || !encrypted) return file;
            file.Dispose(); throw new IOException("此来源不能随机读取，请将密文复制到本机文件夹后重新选择。");
        }
        finally { asset.Close(); }
    }
    private static FileStream OpenFileStream(Java.IO.FileDescriptor fd, FileAccess access)
    {
        using var descriptor = Android.OS.ParcelFileDescriptor.Dup(fd)!;
        var handle = new SafeFileHandle((nint)descriptor.DetachFd(), ownsHandle: true);
        try { return new FileStream(handle, access, 1, false); }
        catch { handle.Dispose(); throw; }
    }
}
