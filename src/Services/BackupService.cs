using System.Buffers.Binary;
using System.Xml.Linq;
using FH6RB.Core;

namespace FH6RB.Services;

public static class BackupService
{
    public static bool Has(string gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath)) return false;
        var resources = GameScanner.ReadRadioResources(gamePath);
        return resources.Overrides.Any() || resources.Backups.Count > 0;
    }

    public static (int Banks, int Langs) RestoreStation(string gamePath, StationInfo station, Action<string>? log = null,
        Action<string>? retainedBackup = null)
    {
        using var transaction = new GameFileTransaction(gamePath);
        transaction.EnsureGameClosed();
        var resources = GameScanner.ReadForRestore(gamePath);
        var cleanup = new List<string>();
        var backups = resources.Backups.ToLookup(path => GameScanner.RadioResources.Key(path[..^4]), StringComparer.OrdinalIgnoreCase);
        if (backups.Count == 0) transaction.LimitToOverlay();
        var banks = resources.Banks.Concat(backups.Select(group => group.Key)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(key => RadioCatalog.TryParseBank(key, out var number, out _) && number == station.Number);
        var baseIds = new Dictionary<string, HashSet<ulong>>(StringComparer.OrdinalIgnoreCase);
        var restoredSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sampleCache = new Dictionary<string, Dictionary<ulong, FevBank.BankTrack>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<ulong, FevBank.BankTrack> Samples(string path)
        {
            if (!sampleCache.TryGetValue(path, out var samples))
            {
                transaction.ExpectBank(path);
                samples = FevBank.ReadTrackInfoFromFile(path).ToDictionary(track => track.Id);
                sampleCache.Add(path, samples);
            }
            return samples;
        }
        var legacyChanges = new Dictionary<string, HashSet<ulong>>(StringComparer.OrdinalIgnoreCase);
        var overlayChanges = new Dictionary<string, HashSet<ulong>>(StringComparer.OrdinalIgnoreCase);
        var legacyRemoved = new HashSet<ulong>();
        var overlayRemoved = new HashSet<ulong>();
        var bankCount = 0;
        foreach (var key in banks)
        {
            var basePath = resources.BasePath(key);
            var overrides = resources.OverridesFor(key).ToArray();
            var bankBackups = backups[key];
            var audioBackup = bankBackups.FirstOrDefault(path => GameScanner.LogicalFileName(path[..^4])
                .EndsWith(".assets.bank", StringComparison.OrdinalIgnoreCase))
                ?? bankBackups.FirstOrDefault(path => basePath is null ||
                    string.Equals(path[..^4], basePath, StringComparison.OrdinalIgnoreCase));
            var baseline = audioBackup ?? basePath;
            if (baseline is not null)
            {
                transaction.ExpectBank(baseline);
                restoredSources.Add(key, baseline);
            }
            var ids = audioBackup is not null ? ValidateBank(audioBackup, audioBackup)
                : baseline is null ? [] : FevBank.ReadCompleteStblIdsFromFile(baseline);
            if (ids is null && overrides.Length > 0) throw new IOException($"Could not read original bank: {baseline}");
            if (ids is not null) baseIds[key] = ids;
            foreach (var backup in bankBackups)
            {
                var isAudio = string.Equals(backup, audioBackup, StringComparison.OrdinalIgnoreCase);
                if (!isAudio)
                {
                    transaction.ExpectBank(backup);
                    ValidateBank(backup, backup);
                }
                if (StageIfDifferent(transaction, backup, backup[..^4]) is not null && isAudio)
                {
                    legacyChanges[key] = ids!;
                    CollectRemoved(basePath, ids!, legacyRemoved);
                }
                cleanup.Add(backup);
            }
            foreach (var overlay in overrides)
            {
                overlayChanges[key] = ids!;
                CollectRemoved(overlay, ids!, overlayRemoved);
                transaction.Delete(overlay);
            }
            if (bankBackups.Any() || overrides.Length > 0) bankCount++;
        }
        foreach (var pair in legacyChanges) overlayChanges.TryAdd(pair.Key, pair.Value);
        overlayRemoved.UnionWith(legacyRemoved);

        var langs = 0;
        var languages = resources.Languages.Concat(backups.Select(group => group.Key).Where(key => key.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var key in languages)
        {
            var backup = backups[key].FirstOrDefault();
            var basePath = resources.BasePath(key);
            var overrides = resources.OverridesFor(key).ToArray();
            if (backup is null && overrides.Length == 0) continue;
            RadioInfo? baseline = basePath is null ? null : ReadRadio(basePath);
            if (baseline is not null) transaction.ExpectRadio(basePath!, baseline);
            var touched = false;
            if (backup is not null)
            {
                var original = ReadRadio(backup);
                transaction.ExpectRadio(backup, original);
                var changed = baseline is null || ResetStation(baseline, original, station.Number, baseIds, legacyChanges,
                    legacyRemoved, resources.BasePath, restoredSources, Samples, log);
                if (baseline is null || SameRadio(baseline, original))
                {
                    StageIfDifferent(transaction, backup, backup[..^4]);
                    cleanup.Add(backup);
                    baseline = original;
                    touched = true;
                }
                else if (changed)
                {
                    baseline.Document.Save(transaction.Stage(basePath!));
                    touched = true;
                }
            }
            foreach (var overlay in overrides)
            {
                var live = ReadRadio(overlay);
                transaction.ExpectRadio(overlay, live);
                var changed = ResetStation(live, baseline, station.Number, baseIds, overlayChanges,
                    overlayRemoved, resources.BankPath, restoredSources, Samples, log);
                if (baseline is null ? !live.Document.Descendants("RadioStation").Any() : SameRadio(live, baseline))
                {
                    transaction.Delete(overlay);
                    touched = true;
                }
                else if (changed)
                {
                    live.Document.Save(transaction.Stage(overlay));
                    touched = true;
                }
            }
            if (touched) langs++;
        }
        transaction.Commit();
        foreach (var path in cleanup) transaction.CleanRestoredBackup(path, retainedBackup);
        log?.Invoke($"Restored station #{station.Number}: {bankCount} banks, {langs} languages.");
        return (bankCount, langs);
    }

    private static void CollectRemoved(string? path, HashSet<ulong> restored, HashSet<ulong> removed)
    {
        if (path is not null && FevBank.ReadCompleteStblIdsFromFile(path) is { } previous)
            removed.UnionWith(previous.Where(id => !restored.Contains(id)));
    }

    private static bool SameRadio(RadioInfo left, RadioInfo right)
    {
        static IEnumerable<XNode> Content(RadioInfo radio) => radio.Document.Nodes()
            .Where(node => node is not XComment comment || comment.Value.Trim() != RadioInfo.XmlMarker + " edited");
        return Content(left).SequenceEqual(Content(right), new XNodeEqualityComparer());
    }

    private static bool ResetStation(RadioInfo live, RadioInfo? original, int number,
        Dictionary<string, HashSet<ulong>> selected, Dictionary<string, HashSet<ulong>> changed,
        HashSet<ulong> removed, Func<string, string?> bankPath, IReadOnlyDictionary<string, string> restoredSources,
        Func<string, Dictionary<ulong, FevBank.BankTrack>> samples, Action<string>? log)
    {
        var before = new XDocument(live.Document);
        static XElement? Station(RadioInfo? radio, int number) => radio?.Document.Descendants("RadioStation")
            .FirstOrDefault(node => (int?)node.Attribute("Number") == number);
        var current = Station(live, number);
        var source = Station(original, number);
        var markers = new HashSet<string>(StringComparer.Ordinal);
        if (source is null) current?.Remove();
        else
        {
            var reference = new RadioStationEditor(source);
            if (current is not null)
            {
                var edited = new RadioStationEditor(current);
                markers.UnionWith(reference.ReadTracks().Where(track => !edited.SameAudioFields(reference, track.SoundName))
                    .Select(track => track.SoundName));
                current.ReplaceWith(new XElement(source));
            }
            else
            {
                var next = source.ElementsAfterSelf("RadioStation").Select(node => (int?)node.Attribute("Number"))
                    .OfType<int>().Select(n => Station(live, n)).FirstOrDefault(node => node is not null);
                if (next is not null) next.AddBeforeSelf(new XElement(source));
                else
                {
                    var container = live.Document.Descendants("RadioStation").FirstOrDefault()?.Parent
                        ?? live.Document.Descendants(source.Parent!.Name).FirstOrDefault()
                        ?? throw new InvalidDataException("Missing RadioStation container.");
                    container.Add(new XElement(source));
                }
            }
            if (live.StationByNumber(number) is { } reset)
                ReconcileBorrowedBanks(reset, current is null ? null : new RadioStationEditor(current), selected, bankPath, samples, log);
        }
        RestoreSharedAudio(live, original, number, selected, changed, markers, removed, bankPath,
            selected.ToDictionary(pair => pair.Key, pair => (HashSet<ulong>?)pair.Value, StringComparer.OrdinalIgnoreCase), restoredSources, samples, log);
        return !XNode.DeepEquals(before, live.Document);
    }

    private static void ReconcileBorrowedBanks(RadioStationEditor editor, RadioStationEditor? previous,
        IReadOnlyDictionary<string, HashSet<ulong>> owned, Func<string, string?> bankPath,
        Func<string, Dictionary<ulong, FevBank.BankTrack>> samples, Action<string>? log)
    {
        var banks = editor.TrackBankNames().ToArray();
        var foreign = banks.Where(bank => RadioCatalog.TryParseBank(bank, out var number, out _) && number != editor.Number).ToArray();
        if (foreign.Length == 0) return;
        var ownBanks = banks.Except(foreign, StringComparer.OrdinalIgnoreCase).ToArray();
        var ownIds = new HashSet<ulong>();
        foreach (var bank in ownBanks)
        {
            if (owned.TryGetValue(bank, out var ids)) ownIds.UnionWith(ids);
            else if (bankPath(bank) is { } path) throw new IOException($"Could not verify track IDs in {path}.");
        }
        var borrowed = new Dictionary<ulong, FevBank.BankTrack>();
        foreach (var bank in foreign)
        {
            if (bankPath(bank) is not { } path) continue;
            foreach (var pair in samples(path)) borrowed.TryAdd(pair.Key, pair.Value);
        }
        var previousTracks = previous?.ReadTracks().ToDictionary(track => track.SoundName);
        foreach (var pair in previousTracks ?? [])
        {
            var id = Lookup.SoundNameToId(pair.Key);
            if (borrowed.ContainsKey(id) && !ownIds.Contains(id) && editor.GetSampleMeta(pair.Key) is null)
                editor.RestoreTrackFrom(previous!, pair.Key);
        }
        foreach (var track in editor.ReadTracks())
        {
            var id = Lookup.SoundNameToId(track.SoundName);
            if (ownIds.Contains(id) || !borrowed.TryGetValue(id, out var sample) || sample.SampleRate <= 0) continue;
            var replaced = previousTracks?.GetValueOrDefault(track.SoundName)?.Replaced == true;
            if (replaced) editor.RestoreAudioFieldsFrom(previous!, track.SoundName, restoreMarkers: true);
            editor.RestoreSharedTiming(track.SoundName, sample.Frames, sample.SampleRate, replaced);
        }
        ownIds.UnionWith(borrowed.Keys);
        editor.ReconcileTracks(ownIds, Lookup.SoundNameToId, log);
    }

    private static void RestoreSharedAudio(RadioInfo radio, RadioInfo? original, int stationNumber,
        IReadOnlyDictionary<string, HashSet<ulong>> selectedBanks, IReadOnlyDictionary<string, HashSet<ulong>> restoredIds,
        IReadOnlySet<string> markerChanges, IReadOnlySet<ulong> removed, Func<string, string?> bankPath,
        Dictionary<string, HashSet<ulong>?> bankIds, IReadOnlyDictionary<string, string> restoredSources,
        Func<string, Dictionary<ulong, FevBank.BankTrack>> samples, Action<string>? log)
    {
        foreach (var (bank, ids) in selectedBanks)
        {
            foreach (var editor in radio.StationsForBank(bank, stationNumber))
            {
                var reference = editor.Number is { } number ? original?.StationByNumber(number) : null;
                foreach (var track in editor.ReadTracks())
                {
                    var restoreMarkers = markerChanges.Contains(track.SoundName);
                    var id = Lookup.SoundNameToId(track.SoundName);
                    if ((!restoreMarkers && !restoredIds.ContainsKey(bank)) || !ids.Contains(id)) continue;
                    if (reference is not null && editor.RestoreAudioFieldsFrom(reference, track.SoundName, restoreMarkers)) continue;
                    if (restoredSources.TryGetValue(bank, out var path) && samples(path).TryGetValue(id, out var sample)
                        && sample.SampleRate > 0)
                        editor.RestoreSharedTiming(track.SoundName, sample.Frames, sample.SampleRate, replaced: false);
                }
                if (removed.Count == 0) continue;

                var union = new HashSet<ulong>();
                bool CompleteBank(string name)
                {
                    if (!bankIds.TryGetValue(name, out var current))
                    {
                        var path = bankPath(name);
                        current = path is null ? null : FevBank.ReadCompleteStblIdsFromFile(path);
                        bankIds.Add(name, current);
                    }
                    if (current is null) return false;
                    union.UnionWith(current);
                    return true;
                }
                if (editor.TrackBankNames().All(CompleteBank))
                    editor.ReconcileTracks(union, Lookup.SoundNameToId, log, removed);
            }
        }
    }

    public static (int Restored, int Failed) Restore(string gamePath, Action<string>? log = null, Action<string>? retainedBackup = null)
    {
        using var transaction = new GameFileTransaction(gamePath);
        transaction.EnsureGameClosed();
        var restored = 0;
        var resources = GameScanner.ReadForRestore(gamePath);
        var backups = resources.Backups;
        if (backups.Count == 0) transaction.LimitToOverlay();
        foreach (var bak in backups)
        {
            transaction.ExpectBank(bak);
            var target = bak[..^4];
            var staged = StageIfDifferent(transaction, bak, target);
            if (GameScanner.LogicalFileName(target).EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                ReadRadio(staged ?? bak, bak);
            else
                ValidateBank(staged ?? bak, bak);
            if (staged is not null) restored++;
        }
        foreach (var path in resources.Overrides)
        {
            transaction.Delete(path);
            restored++;
        }

        transaction.Commit();
        foreach (var path in backups) transaction.CleanRestoredBackup(path, retainedBackup);
        log?.Invoke($"restored {restored} original file(s)");
        return (restored, 0);
    }

    private static string? StageIfDifferent(GameFileTransaction transaction, string backup, string target)
    {
        if (File.Exists(target) && SameContents(backup, target)) return null;
        var staged = transaction.Stage(target);
        Atomic.Copy(backup, staged);
        return staged;
    }

    private static bool SameContents(string source, string target)
    {
        using var left = File.OpenRead(source);
        using var right = File.OpenRead(target);
        if (left.Length != right.Length) return false;

        var a = new byte[64 * 1024];
        var b = new byte[a.Length];
        while (left.Position < left.Length)
        {
            var size = (int)Math.Min(a.Length, left.Length - left.Position);
            left.ReadExactly(a.AsSpan(0, size));
            right.ReadExactly(b.AsSpan(0, size));
            if (!a.AsSpan(0, size).SequenceEqual(b.AsSpan(0, size))) return false;
        }
        return true;
    }

    private static RadioInfo ReadRadio(string path, string? source = null)
    {
        try
        {
            var radio = RadioInfo.Load(path);
            if (!radio.Document.Descendants("RadioStation").Any())
                throw new InvalidDataException("No radio stations were found.");
            return radio;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidDataException)
        {
            throw new IOException($"Invalid RadioInfo: {source ?? path}", ex);
        }
    }

    internal static HashSet<ulong> ValidateBank(string path, string backup)
    {
        try
        {
            var ids = FevBank.ReadCompleteStblIdsFromFile(path) ?? throw new InvalidDataException("Invalid FEV/STBL data.");
            var skeleton = FevBank.ReadSkeleton(path);
            if (skeleton.Empty && ids.Count == 0) return ids;

            var (header, samples) = Fsb5.ReadLayout(skeleton.Fsb5HeaderRegion);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20));
            if (skeleton.Stbl.Count != ids.Count || samples.Count != ids.Count
                || skeleton.Stbl.Select(track => track.Index).Distinct().Count() != ids.Count
                || skeleton.Stbl.Any(track => (uint)track.Index >= (uint)samples.Count)
                || skeleton.DataStartAbs + length > new FileInfo(path).Length)
                throw new InvalidDataException("Invalid FSB5 sample mapping or data size.");
            return ids;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException)
        {
            throw new IOException($"Invalid original bank backup: {backup}", ex);
        }
    }
}
