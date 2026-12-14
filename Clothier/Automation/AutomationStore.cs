using System;
using System.Collections.Generic;
using System.Linq;

namespace Clothier.Automation;

/// <summary> All rules for Clothier's automation sets, on top of <see cref="Configuration"/>. Every change is saved immediately. </summary>
public sealed class AutomationStore
{
    private readonly Configuration config;

    public AutomationStore(Configuration config)
    {
        this.config = config;
        Repair();
    }

    public IReadOnlyList<AutomationSet> Sets
        => config.AutomationSets;

    public bool Enabled
    {
        get => config.AutomationEnabled;
        set
        {
            if (config.AutomationEnabled == value)
                return;

            config.AutomationEnabled = value;
            config.Save();
        }
    }

    public AutomationSet? Get(Guid id)
        => config.AutomationSets.FirstOrDefault(s => s.Id == id);

    public IEnumerable<AutomationSet> SetsFor(string characterName, uint homeWorld)
        => config.AutomationSets.Where(s => s.IsFor(characterName, homeWorld));

    /// <summary> The character's enabled set, if any. </summary>
    public AutomationSet? ActiveSet(string characterName, uint homeWorld)
        => SetsFor(characterName, homeWorld).FirstOrDefault(s => s.Enabled);

    /// <summary> Create a set for a character. A new set is enabled if the character has no enabled set yet. </summary>
    public AutomationSet Create(string name, string characterName, uint homeWorld, Guid? firstDesign = null)
    {
        var set = new AutomationSet
        {
            Name          = UniqueName(characterName, homeWorld, name.Trim().Length > 0 ? name.Trim() : characterName),
            CharacterName = characterName,
            HomeWorld     = homeWorld,
            Enabled       = ActiveSet(characterName, homeWorld) is null,
        };
        if (firstDesign is { } design)
            set.Entries.Add(new AutomationEntry { DesignId = design });

        config.AutomationSets.Add(set);
        config.Save();
        return set;
    }

    public void Rename(AutomationSet set, string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed == set.Name)
            return;

        set.Name = UniqueName(set.CharacterName, set.HomeWorld, trimmed, set);
        config.Save();
    }

    public AutomationSet Duplicate(AutomationSet set)
    {
        var copy = new AutomationSet
        {
            Name          = UniqueName(set.CharacterName, set.HomeWorld, $"{set.Name} (copy)"),
            CharacterName = set.CharacterName,
            HomeWorld     = set.HomeWorld,
            Enabled       = false,
            Entries       = set.Entries.Select(e => new AutomationEntry { DesignId = e.DesignId, Jobs = [.. e.Jobs] }).ToList(),
        };
        config.AutomationSets.Add(copy);
        config.Save();
        return copy;
    }

    public void Delete(AutomationSet set)
    {
        if (config.AutomationSets.Remove(set))
            config.Save();
    }

    /// <summary> Enable or disable a set. Enabling it disables the character's other sets. </summary>
    public void SetEnabled(AutomationSet set, bool enabled)
    {
        if (enabled)
        {
            foreach (var other in SetsFor(set.CharacterName, set.HomeWorld))
                other.Enabled = other == set;
        }
        else
        {
            set.Enabled = false;
        }

        config.Save();
    }

    public AutomationEntry AddEntry(AutomationSet set, Guid designId)
    {
        var entry = new AutomationEntry { DesignId = designId };
        set.Entries.Add(entry);
        config.Save();
        return entry;
    }

    /// <summary> Point an entry at another design, keeping its jobs. Returns the design it used before. </summary>
    public Guid ReplaceEntry(AutomationEntry entry, Guid designId)
    {
        var old = entry.DesignId;
        entry.DesignId = designId;
        config.Save();
        return old;
    }

    public void MoveEntry(AutomationSet set, int from, int to)
    {
        if (from < 0 || from >= set.Entries.Count || to < 0 || to >= set.Entries.Count || from == to)
            return;

        var entry = set.Entries[from];
        set.Entries.RemoveAt(from);
        set.Entries.Insert(to, entry);
        config.Save();
    }

    public void RemoveEntry(AutomationSet set, AutomationEntry entry)
    {
        if (set.Entries.Remove(entry))
            config.Save();
    }

    /// <summary> How many automation entries, across all sets, use a design. </summary>
    public int UsesOf(Guid designId)
        => Sets.Sum(s => s.Entries.Count(e => e.DesignId == designId));

    /// <summary> Remove every entry that uses a design (for a design that was deleted). Returns how many were removed. </summary>
    public int RemoveDesign(Guid designId)
    {
        var removed = Sets.Sum(s => s.Entries.RemoveAll(e => e.DesignId == designId));
        if (removed > 0)
            config.Save();
        return removed;
    }

    /// <summary> Restrict an entry to some jobs; an empty list means every job. </summary>
    public void SetJobs(AutomationEntry entry, IEnumerable<uint> jobs)
    {
        entry.Jobs = jobs.Distinct().Order().ToList();
        config.Save();
    }

    private string UniqueName(string characterName, uint homeWorld, string name, AutomationSet? self = null)
    {
        var taken = SetsFor(characterName, homeWorld).Where(s => s != self).Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = name;
        for (var i = 2; taken.Contains(candidate); ++i)
            candidate = $"{name} ({i})";
        return candidate;
    }

    /// <summary> Keep at most one enabled set per character in case the config was edited by hand. </summary>
    private void Repair()
    {
        var changed = false;
        foreach (var group in config.AutomationSets.GroupBy(s => (s.CharacterName, s.HomeWorld)))
        {
            foreach (var extra in group.Where(s => s.Enabled).Skip(1))
            {
                extra.Enabled = false;
                changed       = true;
            }
        }

        if (changed)
        {
            Plugin.Log.Warning("More than one Clothier automation set was enabled for a character; only the first one stays enabled.");
            config.Save();
        }
    }
}
