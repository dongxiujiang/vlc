using System.Text.Json;
namespace VaultMedia.Library;

public sealed record PlaybackPreferences
{
    public static readonly float[] Rates = [.5f, .75f, 1f, 1.25f, 1.5f, 1.75f, 2f, 2.5f, 3f];
    public static readonly int[] SeekSteps = [5, 10, 15];
    public float Rate { get; init; } = 1f;
    public int SeekSeconds { get; init; } = 10;
    public bool RecursiveFolders { get; init; } = true;
    public bool ChoseEncryptionDestination { get; init; }
    public bool? BrowseCiphertext { get; init; }
    public string? LastFolder { get; init; }
    public string? EncryptionOutputFolder { get; init; }
    public PlaybackPreferences Validate() => this with
    {
        Rate = Rates.Contains(Rate) ? Rate : 1f,
        SeekSeconds = SeekSteps.Contains(SeekSeconds) ? SeekSeconds : 10
    };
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
