using System;
using System.Collections.Generic;
using System.Linq;

namespace Clothier.Folders;

/// <summary>
///   All rules for Clothier's folder tree and design placement, on top of <see cref="Configuration"/>.
///   Every change is saved immediately. A folder ID of null means "Unsorted" for designs and "root" for folders.
/// </summary>
public sealed class FolderStore
{
    private readonly Configuration config;
    private readonly Dictionary<Guid, FolderEntry> byId = [];

    public FolderStore(Configuration config)
    {
        this.config = config;
        Repair();
    }

    public FolderEntry? Get(Guid id)
        => byId.GetValueOrDefault(id);

    /// <summary> The child folders of a folder (or the root folders for null), sorted by name. </summary>
    public IEnumerable<FolderEntry> Children(Guid? parentId)
        => config.Folders.Where(f => f.ParentId == parentId).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary> Every folder, at any depth. </summary>
    public IEnumerable<FolderEntry> All()
        => config.Folders;

    public bool HasChildren(Guid id)
        => config.Folders.Any(f => f.ParentId == id);

    /// <summary> The folder a design is filed in, or null if it is unsorted. </summary>
    public Guid? FolderOf(Guid designId)
        => config.DesignFolders.TryGetValue(designId, out var folder) ? folder : null;

    /// <summary> Check a proposed folder name. Returns an error message, or null if the name is fine. </summary>
    public string? ValidateName(Guid? parentId, string name, Guid? renamingId = null)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            return "The name can't be empty.";

        var clash = config.Folders.Any(f => f.ParentId == parentId
                                         && f.Id != renamingId
                                         && string.Equals(f.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        return clash ? "A folder with that name already exists here." : null;
    }

    public FolderEntry? Create(Guid? parentId, string name)
    {
        if (ValidateName(parentId, name) is not null || (parentId is { } p && !byId.ContainsKey(p)))
            return null;

        var folder = new FolderEntry { ParentId = parentId, Name = name.Trim() };
        config.Folders.Add(folder);
        byId[folder.Id] = folder;
        config.Save();
        return folder;
    }

    public bool Rename(Guid id, string name)
    {
        if (!byId.TryGetValue(id, out var folder) || ValidateName(folder.ParentId, name, id) is not null)
            return false;

        folder.Name = name.Trim();
        config.Save();
        return true;
    }

    /// <summary> Delete a folder. Its designs and subfolders move up to its parent; no design is ever deleted. </summary>
    public bool Delete(Guid id)
    {
        if (!byId.TryGetValue(id, out var folder))
            return false;

        foreach (var child in config.Folders.Where(f => f.ParentId == id))
        {
            child.ParentId = folder.ParentId;
            child.Name     = UniqueName(folder.ParentId, child.Name, child.Id);
        }

        foreach (var designId in config.DesignFolders.Where(kv => kv.Value == id).Select(kv => kv.Key).ToList())
        {
            if (folder.ParentId is { } parent)
                config.DesignFolders[designId] = parent;
            else
                config.DesignFolders.Remove(designId);
        }

        config.Folders.Remove(folder);
        byId.Remove(id);
        config.Save();
        return true;
    }

    /// <summary> Whether <paramref name="folderId"/> can be moved into <paramref name="newParentId"/> (null = root). </summary>
    public bool CanMoveFolder(Guid folderId, Guid? newParentId)
    {
        if (!byId.TryGetValue(folderId, out var folder) || folder.ParentId == newParentId)
            return false;

        // Refuse to move a folder into itself or anything below it.
        for (var current = newParentId; current is { } c; current = byId.GetValueOrDefault(c)?.ParentId)
        {
            if (c == folderId)
                return false;
        }

        return true;
    }

    public bool MoveFolder(Guid folderId, Guid? newParentId)
    {
        if (!CanMoveFolder(folderId, newParentId))
            return false;

        var folder = byId[folderId];
        folder.ParentId = newParentId;
        folder.Name     = UniqueName(newParentId, folder.Name, folderId);
        config.Save();
        return true;
    }

    /// <summary> File a design into a folder, or make it unsorted with null. </summary>
    public bool AssignDesign(Guid designId, Guid? folderId)
    {
        if (FolderOf(designId) == folderId)
            return false;

        if (folderId is { } f)
        {
            if (!byId.ContainsKey(f))
                return false;

            config.DesignFolders[designId] = f;
        }
        else
        {
            config.DesignFolders.Remove(designId);
        }

        config.Save();
        return true;
    }

    /// <summary> The designs filed directly in a folder (or the unsorted designs for null). </summary>
    public IEnumerable<Guid> DesignsIn(Guid? folderId, IEnumerable<Guid> allDesigns)
        => allDesigns.Where(d => FolderOf(d) == folderId);

    /// <summary> The folders from the root down to (and including) a folder; empty for the root. </summary>
    public List<FolderEntry> PathTo(Guid? folderId)
    {
        var path = new List<FolderEntry>();
        for (var current = folderId; current is { } c && byId.TryGetValue(c, out var folder); current = folder.ParentId)
            path.Insert(0, folder);
        return path;
    }

    /// <summary> A direct child folder by name, ignoring case. </summary>
    public FolderEntry? FindChild(Guid? parentId, string name)
        => config.Folders.FirstOrDefault(f => f.ParentId == parentId
                                           && string.Equals(f.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary> The folder at a path of names from the root, or null if any part of it doesn't exist. </summary>
    public FolderEntry? FindPath(IEnumerable<string> segments)
    {
        FolderEntry? current = null;
        foreach (var segment in segments)
        {
            current = FindChild(current?.Id, segment);
            if (current is null)
                return null;
        }

        return current;
    }

    /// <summary>
    /// The folder at a path of names from the root, creating whatever is missing. Existing folders with the same name
    /// are reused, so running this again never makes duplicates. Not saved: call <see cref="Save"/> when done.
    /// </summary>
    public FolderEntry EnsurePath(IReadOnlyList<string> segments, ref int created)
    {
        FolderEntry? current = null;
        foreach (var segment in segments)
        {
            var name  = segment.Trim();
            var child = FindChild(current?.Id, name);
            if (child is null)
            {
                child = new FolderEntry { ParentId = current?.Id, Name = name };
                config.Folders.Add(child);
                byId[child.Id] = child;
                ++created;
            }

            current = child;
        }

        return current ?? throw new ArgumentException("A folder path needs at least one segment.", nameof(segments));
    }

    /// <summary> File a design without saving; call <see cref="Save"/> when done. Returns whether it moved. </summary>
    public bool AssignDesignUnsaved(Guid designId, Guid folderId)
    {
        if (FolderOf(designId) == folderId || !byId.ContainsKey(folderId))
            return false;

        config.DesignFolders[designId] = folderId;
        return true;
    }

    public void Save()
        => config.Save();

    /// <summary> Append " (2)", " (3)", ... until the name is unique among the target's children. </summary>
    private string UniqueName(Guid? parentId, string name, Guid selfId)
    {
        var candidate = name;
        for (var i = 2; ValidateName(parentId, candidate, selfId) is not null; ++i)
            candidate = $"{name} ({i})";
        return candidate;
    }

    /// <summary> Fix up broken config data: duplicate IDs, missing parents, cycles and mappings to missing folders. </summary>
    private void Repair()
    {
        var changed = false;
        byId.Clear();
        foreach (var folder in config.Folders.ToList())
        {
            if (!byId.TryAdd(folder.Id, folder))
            {
                config.Folders.Remove(folder);
                changed = true;
            }
        }

        foreach (var folder in config.Folders)
        {
            if (folder.ParentId is { } p && !byId.ContainsKey(p))
            {
                folder.ParentId = null;
                changed         = true;
            }
        }

        foreach (var folder in config.Folders)
        {
            var seen = new HashSet<Guid> { folder.Id };
            for (var current = folder.ParentId; current is { } c; current = byId[c].ParentId)
            {
                if (!seen.Add(c))
                {
                    folder.ParentId = null;
                    changed         = true;
                    break;
                }
            }
        }

        foreach (var designId in config.DesignFolders.Where(kv => !byId.ContainsKey(kv.Value)).Select(kv => kv.Key).ToList())
        {
            config.DesignFolders.Remove(designId);
            changed = true;
        }

        if (changed)
        {
            Plugin.Log.Warning("Clothier folder data was inconsistent and has been repaired.");
            config.Save();
        }
    }
}
