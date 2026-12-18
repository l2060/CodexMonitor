using System.Text.Json.Serialization;

namespace CodexMonitor;

[JsonSerializable(typeof(LocalIdentity.Data))]
[JsonSerializable(typeof(UserRoute.Change))]
internal partial class StorageJson : JsonSerializerContext;
