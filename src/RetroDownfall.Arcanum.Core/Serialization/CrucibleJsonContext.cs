using System.Text.Json.Serialization;
using RetroDownfall.Arcanum.Core.Crucible;

namespace RetroDownfall.Arcanum.Core.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(CrucibleRun))]
[JsonSerializable(typeof(CrucibleAttempt))]
[JsonSerializable(typeof(CrucibleOutcome))]
public sealed partial class CrucibleJsonContext : JsonSerializerContext;
