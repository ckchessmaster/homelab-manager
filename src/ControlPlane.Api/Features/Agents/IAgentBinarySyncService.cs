using ControlPlane.Api.Features.Agents.Models;

namespace ControlPlane.Api.Features.Agents;

public interface IAgentBinarySyncService
{
    Task<AgentBinaryStatusDto> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<AgentBinarySyncResultDto> SyncBinariesAsync(bool force = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures the local distribution directory holds a binary for <paramref name="arch"/>
    /// (and matches <paramref name="targetVersion"/> when specified), lazily triggering
    /// a coalesced sync on cache miss with a short failure cooldown.
    /// </summary>
    Task<string?> EnsureBinaryAvailableAsync(string arch, string? targetVersion = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);
}
