using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace HedgehogPanel.Application.Repositories;

/// <summary>A user or group that may not stay signed in after the browser closes.</summary>
public sealed record StaySignedInException(Guid Id, string Name);

/// <summary>The users and groups that may not stay signed in.</summary>
public interface IStaySignedInRepository
{
    Task<IReadOnlyList<StaySignedInException>> ListDeniedUsersAsync();

    Task<IReadOnlyList<StaySignedInException>> ListDeniedGroupsAsync();

    /// <summary>Allows or denies the user with <paramref name="username"/>. Returns the user's id, or null if there is none.</summary>
    Task<Guid?> SetUserDeniedAsync(string username, bool denied);

    /// <summary>Allows or denies the members of the group named <paramref name="name"/>. Returns its id, or null if there is none.</summary>
    Task<Guid?> SetGroupDeniedAsync(string name, bool denied);
}
