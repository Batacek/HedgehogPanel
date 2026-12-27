using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace HedgehogPanel.Application.Repositories;

/// <summary>Settings administrators change in the panel, stored as text by key.</summary>
public interface IPanelSettingsRepository
{
    /// <summary>Every stored setting. A setting without a row has its default.</summary>
    Task<IReadOnlyDictionary<string, string>> LoadAllAsync();

    /// <summary>Stores <paramref name="value"/> under <paramref name="key"/>, replacing what was there.</summary>
    /// <param name="updatedBy">The administrator who made the change, when known.</param>
    Task SetAsync(string key, string value, Guid? updatedBy);

    /// <summary>Stores several settings that belong together, all or none of them.</summary>
    Task SetAsync(IReadOnlyDictionary<string, string> values, Guid? updatedBy);

    /// <summary>Deletes what is stored under <paramref name="keys"/>, so these settings have their defaults again.</summary>
    Task RemoveAsync(params string[] keys);
}
