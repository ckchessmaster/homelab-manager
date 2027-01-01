using System.Text.Json.Serialization;

namespace ControlPlane.Api.Features.Agents.Models;

/// <summary>
/// ENROLL_TOKEN WebSocket envelope sent from backend to agent to stage a new token.
/// The raw token is NEVER logged, persisted, or returned in HTTP responses outside
/// the one-time rotate endpoint.
/// </summary>
public record AgentEnrollTokenEnvelope
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "ENROLL_TOKEN";

    [JsonPropertyName("requestId")]
    public string RequestId { get; init; } = string.Empty;

    [JsonPropertyName("token")]
    public string Token { get; init; } = string.Empty;

    [JsonPropertyName("hubUrl")]
    public string? HubUrl { get; init; }

    [JsonPropertyName("nodeId")]
    public string? NodeId { get; init; }
}

/// <summary>
/// ENROLL_TOKEN_ACK message sent from agent back to backend confirming staging status.
/// </summary>
public record AgentEnrollTokenAckMessage
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "ENROLL_TOKEN_ACK";

    [JsonPropertyName("requestId")]
    public string RequestId { get; init; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty; // "staged" | "failed"

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>
/// Request DTO for the enroll-via-agent endpoint.
/// </summary>
public record EnrollHostTokenViaAgentRequest(
    bool RevokeExisting = false,
    bool AcknowledgeLegacyWsRisk = false
);

/// <summary>
/// Response DTO for successful enroll-via-agent (202 Accepted).
/// The raw token is NEVER included in this response.
/// </summary>
public record EnrollHostTokenViaAgentResponse(
    bool Enrolled,
    bool Staged,
    string TokenPrefix,
    DateTimeOffset IssuedAt,
    bool PreviousTokenRetained,
    string Message
);