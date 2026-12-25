namespace HedgehogPanel.Application.Repositories;

/// <summary>
/// What an update of a node did: the address and port it replaced, which may be the same as
/// before, and whether the node lost its pairing because they changed.
/// </summary>
public record NodeUpdate(string PreviousAddress, int PreviousPort, bool PairingRemoved);
