using System.Text.Json.Serialization;

namespace AgentDock.Core.Data;

/// <summary>Source-generated JSON for DB columns (works with trimming/AOT and reflection-disabled hosts).</summary>
[JsonSerializable(typeof(IconSpec))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<string>))]
internal sealed partial class CoreJson : JsonSerializerContext;
