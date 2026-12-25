using System;
using HedgehogPanel.Domain.Enums;

namespace HedgehogPanel.Application.Repositories;

/// <summary>
/// What someone who is not an administrator may know about a node their server runs on. How to
/// reach the node, its daemon and its errors stay with the administrators.
/// </summary>
public sealed record NodeSummary(Guid Guid, string Name, NodeStatus Status);
