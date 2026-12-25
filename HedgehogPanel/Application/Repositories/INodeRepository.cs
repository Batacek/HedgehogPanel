using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Domain.Entities;

namespace HedgehogPanel.Application.Repositories;

public interface INodeRepository
{
    /// <summary>
    /// Retrieves a node by its globally unique identifier (GUID).
    /// </summary>
    Task<Node?> GetByGuidAsync(Guid guid);

    /// <summary>
    /// Retrieves a list of nodes with pagination support.
    /// </summary>
    Task<IReadOnlyList<Node>> ListAsync(int limit, int offset);

    /// <summary>
    /// Retrieves every node that holds a daemon token, ordered by name. Not paginated: the
    /// background checks have to reach all of them.
    /// </summary>
    Task<IReadOnlyList<Node>> ListPairedAsync();

    /// <summary>
    /// Retrieves the nodes that host a server the user owns, ordered by name, with only what
    /// their owner may see. Always read from the database, so it follows a change of ownership.
    /// </summary>
    Task<IReadOnlyList<NodeSummary>> ListForOwnerAsync(Guid userGuid);

    /// <summary>
    /// Creates a new node in the repository.
    /// </summary>
    Task<bool> CreateAsync(Node node);

    /// <summary>
    /// Updates an existing node's details in the repository.
    /// </summary>
    Task<bool> UpdateAsync(Node node);

    /// <summary>
    /// Stores the daemon identity and token from pairing, together with the daemon state.
    /// Leaves the fields an operator edits alone.
    /// </summary>
    Task<bool> SavePairingAsync(Node node);

    /// <summary>
    /// Stores the outcome of contacting a paired daemon: status, versions, last error and
    /// when it was last seen. Only applies while the node still holds the token that was
    /// used, so a result that arrives after the node was paired again is dropped.
    /// Returns false when nothing was stored.
    /// </summary>
    Task<bool> SaveDaemonStateAsync(Node node);

    /// <summary>
    /// Deletes a node by its globally unique identifier (GUID).
    /// </summary>
    Task<bool> DeleteAsync(Guid guid);

    /// <summary>
    /// Pins another daemon key for the node, but only while the stored pin is still
    /// <paramref name="replacing"/> (null for a node that has none). Returns false when nothing changed.
    /// </summary>
    Task<bool> SaveKeyPinAsync(Guid nodeId, string keyPin, string? replacing);

    /// <summary>Counts nodes whose daemon token is stored encrypted.</summary>
    Task<int> CountProtectedTokensAsync();

    /// <summary>
    /// Encrypts daemon tokens still stored in plain text from before tokens were encrypted.
    /// Returns how many were encrypted.
    /// </summary>
    Task<int> ProtectPlainTokensAsync();
}
