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
    /// Updates the name, address, port and description of a node. Another address or port also
    /// removes the pairing, unless a pinned key protects the daemon token: without one, the token
    /// would go to whoever answers at the new address. Returns null when there is no such node.
    /// </summary>
    Task<NodeUpdate?> UpdateAsync(Node node);

    /// <summary>
    /// Stores the daemon identity and token from pairing, together with the daemon state.
    /// Leaves the fields an operator edits alone. Only applies while the node still has the
    /// address and port the daemon was paired at. Returns false when nothing was stored.
    /// </summary>
    Task<bool> SavePairingAsync(Node node);

    /// <summary>
    /// Stores the outcome of contacting a paired daemon: status, versions, last error and
    /// when it was last seen. Only applies while the node still holds the token, the address
    /// and the port that were used, so a result that arrives after the node was paired again
    /// or moved is dropped. Returns false when nothing was stored.
    /// </summary>
    Task<bool> SaveDaemonStateAsync(Node node);

    /// <summary>
    /// Deletes a node by its globally unique identifier (GUID).
    /// </summary>
    Task<bool> DeleteAsync(Guid guid);

    /// <summary>
    /// Pins another daemon key for the node, but only while the stored pin, address and port are
    /// still those of <paramref name="node"/>, the node as it was when the key was seen.
    /// Returns false when nothing changed.
    /// </summary>
    Task<bool> SaveKeyPinAsync(Node node, string keyPin);

    /// <summary>Counts nodes whose daemon token is stored encrypted.</summary>
    Task<int> CountProtectedTokensAsync();

    /// <summary>
    /// Encrypts daemon tokens still stored in plain text from before tokens were encrypted.
    /// Returns how many were encrypted.
    /// </summary>
    Task<int> ProtectPlainTokensAsync();
}
