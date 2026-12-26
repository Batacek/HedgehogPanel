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

    /// <summary>Deletes what is stored under <paramref name="key"/>, so the setting has its default again.</summary>
    Task RemoveAsync(string key);
}
