using RetroDownfall.Arcanum.Core.Storage;

namespace RetroDownfall.Arcanum.Core.Intelligence.Models;

/// <summary>The retained payload a local operator can recover from a held or undelivered work message.</summary>
public sealed record InferenceWorkMessageDraftDto(InferenceWorkMessageReceiptDto Receipt, SessionInputPayload Payload);
