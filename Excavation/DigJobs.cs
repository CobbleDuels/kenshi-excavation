using Meitou.Data.Gameplay.Ai;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Production;

namespace Excavation;

public sealed partial class DigWork
{
    const int FirstDigJob = 7310;
    CharacterTable? _jobCharacters;
    TaskType _savedJob = (TaskType)FirstDigJob;
    LastingId[]? _savedDiggers;

    internal static TaskType RegisterJob(ModContext c)
    {
        for (int code = FirstDigJob; ; code++)
        {
            try { c.AddJobType((TaskType)code, "Dig"); }
            catch (InvalidOperationException e) when (e.Message.Contains("is taken by mod", StringComparison.Ordinal)) { continue; }
            if (code != FirstDigJob) c.Log($"Job type {FirstDigJob} is in use. Dig uses {code}.");
            return (TaskType)code;
        }
    }

    void RestoreJobs(World world)
    {
        if (_jobCharacters is not null) return;
        var table = _jobCharacters = world.Characters;
        if (_savedDiggers is { } saved)
        {
            if (_savedJob != job)
                foreach (var lasting in saved)
                    if (table.TryResolveNext(world.LastingIds.Find(lasting), out int slot) && table.Cold(slot) is { IsPlayer: true } cold)
                    {
                        int at = cold.Jobs.FindIndex(j => j.Type == _savedJob);
                        if (at >= 0) cold.Jobs.RemoveAll(j => j.Type == _savedJob);
                        if (!cold.Jobs.Exists(j => j.Type == job))
                            cold.Jobs.Insert(at < 0 ? cold.Jobs.Count : at, PermaJob.Untargeted(job));
                    }
            return;
        }

        if (job == (TaskType)FirstDigJob)
        {
            for (int slot = 0; slot < table.HighWater; slot++)
                if (table.Cold(slot) is { IsPlayer: true } cold && cold.Jobs.Exists(j => j.Type == job))
                    world.LastingIds.GetOrGive(table.IdOf(slot));
        }
        else if (_readDigs)
            _loadNotice ??= "Dig's job number changed. Reissue any old digging orders.";
    }

    void WriteJobs(BinaryWriter writer)
    {
        var diggers = new List<LastingId>();
        if (_jobCharacters is { } table)
        {
            for (int slot = 0; slot < table.HighWater; slot++)
                if (table.Cold(slot) is { IsPlayer: true, LastingId.IsNone: false } cold && cold.Jobs.Exists(j => j.Type == job))
                    diggers.Add(cold.LastingId);
        }
        else if (_savedDiggers is { } saved) diggers.AddRange(saved);
        writer.Write((int)(_jobCharacters is null ? _savedJob : job));
        writer.Write(diggers.Count);
        foreach (var id in diggers) writer.Write(id.Value);
    }

    void ReadJobs(BinaryReader reader)
    {
        _savedJob = (TaskType)reader.ReadInt32();
        _savedDiggers = new LastingId[reader.ReadInt32()];
        for (int i = 0; i < _savedDiggers.Length; i++) _savedDiggers[i] = new(reader.ReadUInt64());
    }
}
