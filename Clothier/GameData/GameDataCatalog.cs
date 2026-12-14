using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;

namespace Clothier.GameData;

/// <summary> A row of the ClassJob sheet. </summary>
public sealed record JobEntry(uint Id, string Abbreviation, string Name);

/// <summary> Jobs and world names from the game's Excel sheets, built once in the background. </summary>
public sealed class GameDataCatalog
{
    private readonly Task<Data> loading;

    public GameDataCatalog()
        => loading = Task.Run(Build);

    /// <summary> Whether the sheets have been read. Until then the accessors return empty data. </summary>
    public bool IsReady
        => loading.IsCompletedSuccessfully;

    private Data Current
        => IsReady ? loading.Result : Data.Empty;

    /// <summary> All classes and jobs, in sheet order. </summary>
    public IReadOnlyList<JobEntry> Jobs
        => Current.Jobs;

    /// <summary> "All jobs", or the abbreviations of the given ClassJob rows. </summary>
    public string JobsLabel(IReadOnlyCollection<uint> jobs)
        => jobs.Count == 0
            ? "All jobs"
            : string.Join(", ", jobs.Select(id => Current.Jobs.FirstOrDefault(j => j.Id == id)?.Abbreviation ?? $"#{id}"));

    public string WorldName(uint id)
        => Current.Worlds.GetValueOrDefault(id) ?? $"World {id}";

    private static Data Build()
    {
        try
        {
            var dm = Plugin.DataManager;
            var jobs = dm.GetExcelSheet<ClassJob>()
                .Where(j => j.RowId != 0 && !j.Abbreviation.IsEmpty)
                .Select(j => new JobEntry(j.RowId, j.Abbreviation.ExtractText(), j.Name.ExtractText()))
                .ToList();

            var worlds = dm.GetExcelSheet<World>()
                .Where(w => !w.Name.IsEmpty)
                .ToDictionary(w => w.RowId, w => w.Name.ExtractText());

            Plugin.Log.Debug($"Loaded {jobs.Count} jobs and {worlds.Count} worlds.");
            return new Data(jobs, worlds);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Could not read job and world data from the game's sheets.");
            throw;
        }
    }

    private sealed record Data(List<JobEntry> Jobs, Dictionary<uint, string> Worlds)
    {
        public static readonly Data Empty = new([], []);
    }
}
