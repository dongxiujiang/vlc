using System.Text.Json;
namespace VaultMedia.Library;

public sealed record PlaybackPreferences
{
    public const int MaxRecentEncryptionFolders = 10;
    public const string OrientationAuto = "auto", OrientationPortrait = "portrait", OrientationLandscape = "landscape";
    public static readonly string[] OrientationModes = [OrientationAuto, OrientationPortrait, OrientationLandscape];
    public static readonly float[] Rates = [.5f, .75f, 1f, 1.25f, 1.5f, 1.75f, 2f, 2.5f, 3f];
    public static readonly int[] SeekSteps = [5, 10, 15];
    public float Rate { get; init; } = 1f;
    public int SeekSeconds { get; init; } = 10;
    public int Volume { get; init; } = 100;
    public string OrientationLock { get; init; } = OrientationAuto;
    public bool RecursiveFolders { get; init; } = true;
    public bool ChoseEncryptionDestination { get; init; }
    public bool? BrowseCiphertext { get; init; }
    public string? LastFolder { get; init; }
    public string? LastEncryptionSourceFolder { get; init; }
    public string? EncryptionOutputFolder { get; init; }
    public string[] RecentEncryptionFolders { get; init; } = [];

    public PlaybackPreferences Validate() => this with
    {
        Rate = Rates.Contains(Rate) ? Rate : 1f,
        SeekSeconds = SeekSteps.Contains(SeekSeconds) ? SeekSeconds : 10,
        Volume = Math.Clamp(Volume, 0, 100),
        OrientationLock = NormalizeOrientation(OrientationLock),
        RecentEncryptionFolders = NormalizeRecent(RecentEncryptionFolders, StringComparison.OrdinalIgnoreCase)
    };

    public static string NormalizeOrientation(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return OrientationAuto;
        var trimmed = mode.Trim();
        if (string.Equals(trimmed, OrientationPortrait, StringComparison.OrdinalIgnoreCase)) return OrientationPortrait;
        if (string.Equals(trimmed, OrientationLandscape, StringComparison.OrdinalIgnoreCase)) return OrientationLandscape;
        return OrientationAuto;
    }

    public PlaybackPreferences RememberEncryptionFolder(string? folder, StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        if (string.IsNullOrWhiteSpace(folder)) return this;
        var trimmed = folder.Trim();
        var list = new List<string>(MaxRecentEncryptionFolders) { trimmed };
        foreach (var existing in RecentEncryptionFolders ?? [])
        {
            if (string.IsNullOrWhiteSpace(existing)) continue;
            var item = existing.Trim();
            if (!list.Any(x => string.Equals(x, item, comparison)))
            {
                list.Add(item);
                if (list.Count >= MaxRecentEncryptionFolders) break;
            }
        }
        return this with { RecentEncryptionFolders = [.. list] };
    }

    public PlaybackPreferences RetainEncryptionFolders(Func<string, string?> normalize, StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        var list = new List<string>(MaxRecentEncryptionFolders);
        foreach (var existing in RecentEncryptionFolders ?? [])
        {
            if (string.IsNullOrWhiteSpace(existing)) continue;
            var kept = normalize(existing.Trim());
            if (string.IsNullOrWhiteSpace(kept)) continue;
            if (!list.Any(x => string.Equals(x, kept, comparison)))
            {
                list.Add(kept);
                if (list.Count >= MaxRecentEncryptionFolders) break;
            }
        }
        return this with { RecentEncryptionFolders = [.. list] };
    }

    private static string[] NormalizeRecent(string[]? folders, StringComparison comparison)
    {
        if (folders is null || folders.Length == 0) return [];
        var list = new List<string>(Math.Min(folders.Length, MaxRecentEncryptionFolders));
        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var item = folder.Trim();
            if (!list.Any(x => string.Equals(x, item, comparison)))
            {
                list.Add(item);
                if (list.Count >= MaxRecentEncryptionFolders) break;
            }
        }
        return [.. list];
    }

    public bool Equals(PlaybackPreferences? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return Rate.Equals(other.Rate)
            && SeekSeconds == other.SeekSeconds
            && Volume == other.Volume
            && string.Equals(OrientationLock, other.OrientationLock, StringComparison.Ordinal)
            && RecursiveFolders == other.RecursiveFolders
            && ChoseEncryptionDestination == other.ChoseEncryptionDestination
            && BrowseCiphertext == other.BrowseCiphertext
            && string.Equals(LastFolder, other.LastFolder, StringComparison.Ordinal)
            && string.Equals(LastEncryptionSourceFolder, other.LastEncryptionSourceFolder, StringComparison.Ordinal)
            && string.Equals(EncryptionOutputFolder, other.EncryptionOutputFolder, StringComparison.Ordinal)
            && (RecentEncryptionFolders ?? []).SequenceEqual(other.RecentEncryptionFolders ?? [], StringComparer.Ordinal);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Rate);
        hash.Add(SeekSeconds);
        hash.Add(Volume);
        hash.Add(OrientationLock, StringComparer.Ordinal);
        hash.Add(RecursiveFolders);
        hash.Add(ChoseEncryptionDestination);
        hash.Add(BrowseCiphertext);
        hash.Add(LastFolder, StringComparer.Ordinal);
        hash.Add(LastEncryptionSourceFolder, StringComparer.Ordinal);
        hash.Add(EncryptionOutputFolder, StringComparer.Ordinal);
        foreach (var folder in RecentEncryptionFolders ?? []) hash.Add(folder, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    public long SeekTarget(long currentMs, long lengthMs, int direction)
    {
        var ceiling = lengthMs > 0 ? lengthMs - 1 : long.MaxValue;
        var start = Math.Clamp(currentMs, 0, ceiling); var delta = (long)Validate().SeekSeconds * 1000;
        return direction >= 0 ? start + Math.Min(delta, ceiling - start) : start - Math.Min(delta, start);
    }

    public static PlaybackPreferences Load(string path)
    {
        try { return (JsonSerializer.Deserialize(File.ReadAllText(path), VaultMediaJsonContext.Default.PlaybackPreferences) ?? new()).Validate(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".partial";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(Validate(), VaultMediaJsonContext.Default.PlaybackPreferences)); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
