using System.Text.Json.Serialization;
namespace VaultMedia.Library;

[JsonSerializable(typeof(PlaybackPreferences))]
[JsonSerializable(typeof(MediaPreview))]
internal partial class VaultMediaJsonContext : JsonSerializerContext { }
