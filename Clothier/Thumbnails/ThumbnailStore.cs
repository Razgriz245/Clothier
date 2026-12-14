using System;
using System.IO;
using System.Linq;
using Dalamud.Interface.Textures.TextureWraps;

namespace Clothier.Thumbnails;

/// <summary>
///   Thumbnails for designs, stored in Clothier's own config directory: a 512px picture (the name in the config) for
///   the preview and a 256px "-s" copy for the grid. Older thumbnails are a single 256px PNG with no copy.
/// </summary>
public sealed class ThumbnailStore
{
    private readonly Configuration config;

    public string Directory { get; }

    public ThumbnailStore(Configuration config)
    {
        this.config = config;
        Directory   = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "thumbnails");
        System.IO.Directory.CreateDirectory(Directory);
        DropMissing();
    }

    public bool Has(Guid designId)
        => config.Thumbnails.ContainsKey(designId);

    /// <summary> A new, unique file name for a design's thumbnail. A new name per capture avoids Dalamud's per-path texture cache. </summary>
    public static string NewFileName(Guid designId, string extension)
        => $"{designId:N}-{DateTime.UtcNow:yyyyMMddHHmmssfff}{extension}";

    /// <summary> The grid copy's file name for a thumbnail file. </summary>
    public static string SmallNameOf(string fileName)
        => $"{Path.GetFileNameWithoutExtension(fileName)}-s{Path.GetExtension(fileName)}";

    public string PathOf(string fileName)
        => Path.Combine(Directory, fileName);

    /// <summary> Record a newly saved thumbnail and delete the one it replaces. </summary>
    public void Set(Guid designId, string fileName)
    {
        config.Thumbnails.TryGetValue(designId, out var old);
        config.Thumbnails[designId] = fileName;
        config.Save();
        if (old is not null && old != fileName)
            TryDelete(old);
    }

    /// <summary> Give <paramref name="targetId"/> its own copy of <paramref name="sourceId"/>'s thumbnail. Returns false if there is none or copying failed. </summary>
    public bool CopyFrom(Guid sourceId, Guid targetId)
    {
        if (!config.Thumbnails.TryGetValue(sourceId, out var source))
            return false;

        var fileName = NewFileName(targetId, Path.GetExtension(source));
        try
        {
            File.Copy(PathOf(source), PathOf(fileName));
            if (File.Exists(PathOf(SmallNameOf(source))))
                File.Copy(PathOf(SmallNameOf(source)), PathOf(SmallNameOf(fileName)));
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Could not copy thumbnail {source}.");
            return false;
        }

        Set(targetId, fileName);
        return true;
    }

    public void Remove(Guid designId)
    {
        if (!config.Thumbnails.Remove(designId, out var old))
            return;

        config.Save();
        TryDelete(old);
    }

    /// <summary> The full-size thumbnail texture (for the preview), or null if there is none or it hasn't loaded yet. </summary>
    public IDalamudTextureWrap? Texture(Guid designId)
        => config.Thumbnails.TryGetValue(designId, out var file)
            ? Plugin.TextureProvider.GetFromFile(PathOf(file)).GetWrapOrDefault()
            : null;

    /// <summary> The grid-size copy of the thumbnail, or the full picture for older thumbnails that have none. </summary>
    public IDalamudTextureWrap? GridTexture(Guid designId)
    {
        if (!config.Thumbnails.TryGetValue(designId, out var file))
            return null;

        // Remember which files have a copy, so the disk isn't checked every frame.
        if (!hasSmall.TryGetValue(file, out var small))
            hasSmall[file] = small = File.Exists(PathOf(SmallNameOf(file)));
        return Plugin.TextureProvider.GetFromFile(PathOf(small ? SmallNameOf(file) : file)).GetWrapOrDefault();
    }

    private readonly System.Collections.Generic.Dictionary<string, bool> hasSmall = [];

    private void TryDelete(string fileName)
    {
        hasSmall.Remove(fileName);
        try
        {
            File.Delete(PathOf(fileName));
            File.Delete(PathOf(SmallNameOf(fileName)));
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Could not delete old thumbnail {fileName}.");
        }
    }

    /// <summary> Forget thumbnails whose file was deleted outside Clothier. </summary>
    private void DropMissing()
    {
        var missing = config.Thumbnails.Where(kv => !File.Exists(PathOf(kv.Value))).Select(kv => kv.Key).ToList();
        if (missing.Count == 0)
            return;

        foreach (var id in missing)
            config.Thumbnails.Remove(id);
        config.Save();
    }
}
