using System;
using System.Collections.Generic;

namespace Clothier.Automation;

/// <summary> A Clothier automation set: designs applied in order to one character whenever automation runs. </summary>
[Serializable]
public class AutomationSet
{
    public Guid                  Id            { get; set; } = Guid.NewGuid();
    public string                Name          { get; set; } = string.Empty;
    public string                CharacterName { get; set; } = string.Empty;
    public uint                  HomeWorld     { get; set; }
    public bool                  Enabled       { get; set; }
    public List<AutomationEntry> Entries       { get; set; } = [];

    public bool IsFor(string characterName, uint homeWorld)
        => HomeWorld == homeWorld && string.Equals(CharacterName, characterName, StringComparison.Ordinal);
}

/// <summary> One design in a set. It applies on every job if <see cref="Jobs"/> is empty, otherwise only on those ClassJob rows. </summary>
[Serializable]
public class AutomationEntry
{
    public Guid       DesignId { get; set; }
    public List<uint> Jobs     { get; set; } = [];

    public bool AppliesTo(uint job)
        => Jobs.Count == 0 || Jobs.Contains(job);
}
