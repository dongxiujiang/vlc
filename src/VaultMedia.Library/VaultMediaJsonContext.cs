using System.Text.Json.Serialization;
namespace VaultMedia.Library;

[JsonSerializable(typeof(PlaybackPreferences))]
internal partial class VaultMediaJsonContext : JsonSerializerContext { }
