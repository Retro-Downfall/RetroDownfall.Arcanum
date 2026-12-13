using System.Text.Json.Serialization;

namespace RetroDownfall.Arcanum.Core.Intelligence.Models;

[JsonConverter(typeof(JsonStringEnumConverter<ProviderCallPhase>))]
public enum ProviderCallPhase
{
    [JsonStringEnumMemberName("started")]
    Started,

    [JsonStringEnumMemberName("active")]
    Active,

    [JsonStringEnumMemberName("completed")]
    Completed,
}

/// <summary>Content-free observations from one streaming provider call.</summary>
public sealed record ProviderCallProgress(
    string ModelCallId,
    ProviderCallPhase Phase,
    long ElapsedMilliseconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? FirstActivityMilliseconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? FinishReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ProviderCallUsage? Usage = null);

/// <summary>Provider-reported counts for this call. An omitted count is unavailable.</summary>
public sealed record ProviderCallUsage(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? InputTokens,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? OutputTokens,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? TotalTokens,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? CachedInputTokens,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? ReasoningTokens);
