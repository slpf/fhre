using System.Text.Json;
using System.Xml.Linq;
using FH6RB.Core;

namespace FH6RB.Services;

public sealed class BackupVariant
{
    public string Variant { get; set; } = "";
    public string BankName { get; set; } = "";
    public string BankFile { get; set; } = "";
}

public sealed class BackupTrack
{
    public string SoundName { get; set; } = "";
    public string Role { get; set; } = "";
    public string Bank { get; set; } = "";
    public ulong? BankId { get; set; }
    public string? DisplayName { get; set; }
    public string? Artist { get; set; }
    public long SampleLength { get; set; }
    public int SampleRate { get; set; }
    public double? GainDb { get; set; }
    public NormalizationOverride? Normalization { get; set; }
    public bool Enabled { get; set; } = true;
    public Dictionary<string, long>? Markers { get; set; }
    public string[]? EditedMarkers { get; set; }
    public string Audio { get; set; } = "";
}

public sealed class BackupManifest
{
    public string Format { get; set; } = "FH6RB-BACKUP";
    public int Version { get; set; } = 2;
    public string Name { get; set; } = "";
    public string CreatedUtc { get; set; } = "";
    public string GameLabel { get; set; } = "";
    public int StationNumber { get; set; }
    public string StationName { get; set; } = "";
    public string Variant { get; set; } = "";
    public string BankName { get; set; } = "";
    public string? EditorLanguage { get; set; }
    public List<BackupVariant> Variants { get; set; } = [];
    public List<string> Languages { get; set; } = [];
    public Dictionary<string, string> OverlayFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<BackupTrack> Tracks { get; set; } = [];
    public int TrackCount { get; set; }
    public int CustomCount { get; set; }
    public int EnabledCount { get; set; }
}

public sealed record BackupEntry(string Folder, BackupManifest Manifest)
{
    internal IReadOnlyList<string> SkippedLanguages { get; init; } = [];
}

public sealed record BackupTrackSource(
    string SoundName,
    bool IsCustom,
    bool IsReplacing,
    bool Replaced,
    string? SourcePath,
    string? ReplacementPath,
    int SubIndex,
    string? DisplayName,
    string? Artist,
    long SampleLength,
    int SampleRate,
    double? GainDb,
    bool Enabled,
    Dictionary<string, long>? Markers,
    NormalizationOverride? Normalization = null,
    ulong? BankId = null,
    string[]? EditedMarkers = null,
    bool RestoreOriginalMarkers = false,
    bool ResetReplacementMarkers = false);

public static class StationBackupService
{
    public static string Root => Path.Combine(AppContext.BaseDirectory, "backups");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static List<BackupEntry> List()
    {
        var result = new List<BackupEntry>();
        var root = Root;
        if (!Directory.Exists(root)) return result;

        try
        {
            ReadBackups(root, result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Line($"backup: could not list {root}: {ex}");
        }

        return result.OrderByDescending(e => e.Manifest.CreatedUtc).ToList();
    }

    private static void ReadBackups(string root, List<BackupEntry> result)
    {
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (Path.GetFileName(dir).StartsWith(".pending-", StringComparison.OrdinalIgnoreCase)) continue;

            var mf = Path.Combine(dir, "manifest.json");

            if (!File.Exists(mf))
            {
                continue;
            }

            try
            {
                var m = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(mf));

                if (m is not null)
                {
                    result.Add(new BackupEntry(dir, m));
                }
            }
            catch (Exception ex)
            {
                Log.Line($"backup manifest read failed ({mf}): {ex}");
            }
        }
    }

    public static bool Matches(BackupManifest m, string gamePath, StationInfo station)
    {
        var resources = GameScanner.ReadRadioResources(gamePath);
        return station.Number == m.StationNumber && Matches(m, GameLabel(gamePath, resources), resources);
    }

    internal static bool Matches(BackupManifest m, string gameLabel, GameScanner.RadioResources resources)
    {
        if (gameLabel != m.GameLabel) return false;
        if (!string.IsNullOrEmpty(m.BankName)) return resources.BankPath(m.BankName) is not null;
        return m.Variants.Count > 0 && m.Variants.All(v => InstalledBank(resources, v.BankName, v.BankFile) is not null
            || m.OverlayFiles.ContainsKey(v.BankFile));
    }

    private static string? InstalledBank(GameScanner.RadioResources resources, string name, string? archivedFile)
    {
        var path = resources.BankPath(name);
        if (path is not null && archivedFile?.EndsWith(".assets.bank", StringComparison.OrdinalIgnoreCase) == true
            && !GameScanner.LogicalFileName(path).EndsWith(".assets.bank", StringComparison.OrdinalIgnoreCase)) return null;
        return path;
    }

    public static BackupEntry Create(string name, string gamePath, StationInfo station, string variant,
        IReadOnlyList<BackupTrackSource> sources, Action<string>? log = null) =>
        Create(name, gamePath, station, variant, sources, Root, log ?? Log.Line);

    internal static BackupEntry CreateFromEditor(string name, string gamePath, StationInfo station, string variant,
        IReadOnlyList<BackupTrackSource> sources, string? language, string bankPath, BankFileStamp stamp, Action<string> log) =>
        Create(name, gamePath, station, variant, sources, Root, log, language, (bankPath, stamp));

    private static BackupEntry Create(string name, string gamePath, StationInfo station, string variant,
        IReadOnlyList<BackupTrackSource> sources, string root, Action<string> log, string? editorLanguage = null,
        (string Path, BankFileStamp Stamp)? loadedBank = null)
    {
        if (!station.Variants.Contains(variant, StringComparer.Ordinal))
        {
            throw new ArgumentException("Select a valid station bank variant.", nameof(variant));
        }

        var token = Guid.NewGuid().ToString("N");
        var id = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}_{Sanitize(name)}_{token}";
        var destination = Path.GetFullPath(Path.Combine(root, id));
        try
        {
            Directory.CreateDirectory(destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Could not create a backup folder in {root}: {ex.Message}", ex);
        }

        try
        {
            log($"backup: saving station #{station.Number} variant={variant} game={gamePath} destination={destination}");
            return CreateBackup(name, gamePath, station, variant, sources, destination, log, editorLanguage, loadedBank);
        }
        finally
        {
            try
            {
                if (!File.Exists(Path.Combine(destination, "manifest.json"))) Directory.Delete(destination, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"backup: could not remove incomplete backup {destination}: {ex}");
            }
        }
    }

    private static BackupEntry CreateBackup(string name, string gamePath, StationInfo station, string variant,
        IReadOnlyList<BackupTrackSource> sources, string folder, Action<string> log, string? editorLanguage,
        (string Path, BankFileStamp Stamp)? loadedBank)
    {
        var audioDir = Path.Combine(folder, "audio");
        Directory.CreateDirectory(audioDir);

        RadioInfo? radio = null;
        var languages = new List<string>();
        var overlayFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var skippedLanguages = new List<string>();
        var resources = GameScanner.ReadRadioResources(gamePath);
        using var editorBank = loadedBank is { } loaded ? File.OpenRead(loaded.Path) : null;
        if (loadedBank is { } expected && (!string.Equals(expected.Path, resources.BankPath(station.BankName(variant)),
                StringComparison.OrdinalIgnoreCase) || BankFileStamp.Read(editorBank!) != expected.Stamp))
            throw new IOException($"The bank changed since it was opened: {expected.Path}. Reload the station before saving a backup.");

        var pendingRestores = sources.Where(t => t.RestoreOriginalMarkers).ToArray();
        var pendingResets = sources.Where(t => t.ResetReplacementMarkers).ToArray();
        var languageFiles = resources.Languages
            .OrderByDescending(file => LangCode(file).StartsWith("en", StringComparison.OrdinalIgnoreCase));
        var xmlDir = Path.Combine(folder, "xml");
        Directory.CreateDirectory(xmlDir);
        foreach (var languageFile in languageFiles)
        {
            var path = resources.LanguagePath(languageFile);
            XElement? stationNode;
            RadioInfo localized;
            try
            {
                localized = RadioInfo.Load(path ?? throw new FileNotFoundException($"RadioInfo not found: {languageFile}"));
                stationNode = localized.Document.Descendants("RadioStation")
                    .FirstOrDefault(s => (int?) s.Attribute("Number") == station.Number);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException
                or FormatException or OverflowException)
            {
                skippedLanguages.Add(languageFile);
                log($"backup: skipped localization {path ?? languageFile}: {ex}");
                continue;
            }

            if (stationNode is null) continue;

            var snapshot = new RadioStationEditor(stationNode);
            if (pendingRestores.Length > 0 && resources.OriginalPath(path!) is { } originalPath
                && RadioInfo.Load(originalPath).StationByNumber(station.Number) is { } original)
                foreach (var t in pendingRestores) snapshot.RestoreAudioFieldsFrom(original, t.SoundName, restoreMarkers: true);
            foreach (var t in pendingResets)
            {
                if (!snapshot.ApplyReplacement(t.SoundName, t.SampleLength, t.SampleRate)) continue;
                if (t.IsCustom) snapshot.ClearReplacement(t.SoundName);
                if (t.Markers is { Count: > 0 } positions) snapshot.SetMarkers(t.SoundName, positions, t.SampleRate);
            }
            if (resources.OverlayOnlyPath(path!) is { } xmlRelative)
            {
                overlayFiles.Add(languageFile, xmlRelative);
                var template = TemplatePath(folder, languageFile);
                Atomic.Write(template, stream => localized.Document.Save(stream));
            }
            var language = LangCode(languageFile);
            Atomic.Write(Path.Combine(xmlDir, language + ".xml"), stationNode.ToString(SaveOptions.DisableFormatting));
            languages.Add(language);
            radio ??= localized;
        }

        if (radio is null)
        {
            throw new InvalidDataException("No readable RadioInfo contains the selected station. See the log for details.");
        }

        var tracks = new List<BackupTrack>();
        var variants = new List<BackupVariant>();
        var key = 0;

        foreach (var v in station.Variants)
        {
            var bankName = station.BankName(v);
            var bankPath = resources.BankPath(bankName)
                ?? throw new FileNotFoundException($"Station bank not found: {bankName}");

            var bankFile = GameScanner.LogicalFileName(bankPath);
            using var pinnedBank = File.OpenRead(bankPath);
            if (resources.OverlayOnlyPath(bankPath) is { } bankRelative)
            {
                overlayFiles.Add(bankFile, bankRelative);
                FevBank.SaveBackupTemplate(bankPath, TemplatePath(folder, bankFile));
            }
            var variantSources = v == variant
                ? sources
                : ReadDiskSources(bankPath, radio, station.Number);
            if (variantSources.Count == 0) ValidateEmptyBank(bankPath);
            var before = tracks.Count;
            TrackPack.SampleReader? reader = null;

            try
            {
                foreach (var s in variantSources)
                {
                    var role = s.IsCustom ? "custom" : (s.IsReplacing || s.Replaced) ? "replacement" : "default";
                    var copyFrom = s.IsReplacing ? s.ReplacementPath : s.SubIndex < 0 ? s.SourcePath : null;
                    var extract = !s.IsReplacing && s.SubIndex >= 0;
                    var ext = extract ? ".fsb" : Path.GetExtension(copyFrom);
                    if (string.IsNullOrEmpty(ext)) ext = ".fsb";
                    var rel = $"audio/{key}{ext}";
                    var abs = Path.Combine(folder, rel);

                    SaveTrackAudio(s, bankPath, abs, extract, copyFrom, ref reader);

                    tracks.Add(new BackupTrack
                    {
                        SoundName = s.SoundName,
                        Role = role,
                        Bank = bankName,
                        BankId = s.BankId,
                        DisplayName = s.DisplayName,
                        Artist = s.Artist,
                        SampleLength = s.SampleLength,
                        SampleRate = s.SampleRate,
                        GainDb = s.GainDb,
                        Normalization = ext.Equals(".fsb", StringComparison.OrdinalIgnoreCase) ? null : s.Normalization,
                        Enabled = s.Enabled,
                        Markers = s.Markers is { Count: > 0 } ? new Dictionary<string, long>(s.Markers) : null,
                        EditedMarkers = s.EditedMarkers,
                        Audio = rel,
                    });
                    key++;
                }
            }
            finally { reader?.Dispose(); }

            variants.Add(new BackupVariant
            {
                Variant = v,
                BankName = bankName,
                BankFile = bankFile,
            });
            log($"backup: {bankName}: {tracks.Count - before} track(s)");
        }

        if (tracks.Count == 0) throw new InvalidDataException("The station backup contains no audio tracks.");

        var manifest = new BackupManifest
        {
            Version = 3,
            Name = name,
            CreatedUtc = DateTime.UtcNow.ToString("o"),
            GameLabel = GameLabel(gamePath, resources),
            StationNumber = station.Number,
            StationName = station.Name,
            Variant = variant,
            EditorLanguage = editorLanguage is null or "*" ? editorLanguage : LangCode(editorLanguage),
            BankName = "",
            Variants = variants,
            Languages = languages,
            OverlayFiles = overlayFiles,
            Tracks = tracks,
            TrackCount = tracks.Count,
            CustomCount = tracks.Count(t => t.Role == "custom"),
            EnabledCount = tracks.Count(t => t.Enabled),
        };

        resources.VerifySelection(gamePath);
        Atomic.Write(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(manifest, JsonOpts));
        log($"backup created: {folder} ({variants.Count} bank(s), {tracks.Count} track(s))");

        return new BackupEntry(folder, manifest) { SkippedLanguages = skippedLanguages };
    }

    private static void SaveTrackAudio(BackupTrackSource track, string bankPath, string output, bool extract, string? copyFrom,
        ref TrackPack.SampleReader? reader)
    {
        try
        {
            if (extract)
            {
                reader ??= new TrackPack.SampleReader(bankPath);
                reader.ValidateSample(track.SubIndex, track.BankId, track.SoundName);
                using var stream = File.Create(output);
                reader.CopySample(track.SubIndex, stream);
            }
            else
            {
                if (string.IsNullOrEmpty(copyFrom)) throw new FileNotFoundException("No audio source is available.");
                Atomic.Copy(copyFrom, output);
                if (new FileInfo(output).Length == 0) throw new InvalidDataException("The audio source is empty.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            var source = extract ? $"{bankPath} (sample {track.SubIndex})" : copyFrom ?? bankPath;
            throw new IOException($"Could not save track '{track.SoundName}' from {source}: {ex.Message}", ex);
        }
    }

    private static List<BackupTrackSource> ReadDiskSources(string bankPath, RadioInfo radio, int stationNumber)
    {
        var result = BankReader.ReadTracks(bankPath, radio, stationNumber);

        if (result.Error is { } err)
        {
            throw new IOException($"Could not read station bank {bankPath}: {err}");
        }

        return result.Tracks
            .Select(t => new BackupTrackSource(
                t.SoundName,
                IsCustom: t.Origin == TrackOrigin.Custom,
                IsReplacing: false,
                Replaced: t.Replaced,
                SourcePath: null,
                ReplacementPath: null,
                SubIndex: t.SubIndex,
                DisplayName: t.DisplayName,
                Artist: t.Artist,
                SampleLength: t.SampleLength,
                SampleRate: t.SampleRate,
                GainDb: null,
                Enabled: t.Enabled,
                Markers: t.Markers is { Count: > 0 } ? new Dictionary<string, long>(t.Markers) : null,
                BankId: t.BankId))
            .ToList();
    }

    private static void ValidateEmptyBank(string bankPath)
    {
        try
        {
            if (FevBank.ReadCompleteStblIdsFromFile(bankPath) is not { Count: 0 })
            {
                throw new InvalidDataException("The bank has tracks, but no audio sources were found.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new IOException($"Could not validate station bank {bankPath}: {ex.Message}", ex);
        }
    }

    public static HashSet<string> CollectOccupiedCustomNames(string gamePath, IReadOnlyCollection<string>? excludeBankNames) =>
        CollectOccupiedCustomNames(GameScanner.ReadRadioResources(gamePath), excludeBankNames);

    private static HashSet<string> CollectOccupiedCustomNames(GameScanner.RadioResources resources, IReadOnlyCollection<string>? excludeBankNames)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var excluded = excludeBankNames is null
            ? null
            : new HashSet<string>(excludeBankNames, StringComparer.OrdinalIgnoreCase);

        foreach (var bankName in resources.Banks)
        {
            if (excluded is not null && excluded.Contains(bankName))
            {
                continue;
            }

            var bankPath = resources.BankPath(bankName);
            if (bankPath is null || !File.Exists(bankPath))
            {
                continue;
            }

            try
            {
                var ids = FevBank.ReadStblIdsFromFile(bankPath);
                foreach (var (_, _, sn) in Naming.ScanCustomTracks(ids))
                {
                    set.Add(sn);
                }
            }
            catch
            {
            }
        }

        return set;
    }

    public static async Task<(int Banks, int Langs)> RestoreAsync(BackupEntry e, string gamePath,
        AppSettings settings, Action<string>? log = null)
    {
        var missingTools = Tools.MissingForBuild().ToList();
        if (missingTools.Count > 0)
        {
            throw new InvalidOperationException($"Backup restore: missing {string.Join(", ", missingTools)}.");
        }

        using var transaction = new GameFileTransaction(GameScanner.MediaRoot(gamePath, true));
        transaction.EnsureGameClosed();
        var resources = GameScanner.ReadForRestore(gamePath);
        var m = e.Manifest;

        var tracks = m.Tracks;
        if (tracks.Count == 0)
        {
            tracks = LoadLegacyTracks(e, m, log);
        }

        var groups = GroupByBank(m, tracks, includeEmpty: m.Version >= 2 && m.Tracks.Count > 0);

        if (groups.Count == 0)
        {
            throw new InvalidOperationException("backup contains no restorable banks");
        }

        if (m.Variants.Count > 1)
        {
            log?.Invoke($"restore: {groups.Count} bank(s): {string.Join(", ", groups.Select(g => g.Bank))}");
        }

        var bankPaths = new List<(string Bank, string Source, string Target, bool Missing, List<BackupTrack> Tracks)>();
        foreach (var group in groups)
        {
            var file = m.Variants.FirstOrDefault(v => string.Equals(v.BankName, group.Bank, StringComparison.OrdinalIgnoreCase))?.BankFile;
            var source = InstalledBank(resources, group.Bank, file);
            var missingBank = source is null;
            string target;
            if (source is null)
            {
                if (file is null || !m.OverlayFiles.TryGetValue(file, out var relative)
                    || !string.Equals(GameScanner.RadioResources.Key(file), group.Bank, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The backup has no template for the missing bank {group.Bank}.");
                target = resources.OverlayTarget(relative, file);
                source = TemplatePath(e.Folder, file);
            }
            else target = resources.WritePath(source);
            transaction.ExpectBank(source);
            bankPaths.Add((group.Bank, source, target, missingBank, group.Tracks));
        }

        var xmlTargets = resources.Languages.Select(language => resources.LanguagePath(language)!).ToList();
        var missingLanguages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fallback = xmlTargets.OrderByDescending(path => LangCode(path).Equals("en", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
        foreach (var language in m.Languages.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var file = $"RadioInfo_{language}.xml";
            if (resources.LanguagePath(file) is not null) continue;
            string target;
            string template;
            if (m.OverlayFiles.TryGetValue(file, out var relative))
            {
                target = resources.OverlayTarget(relative, file);
                template = fallback ?? TemplatePath(e.Folder, file);
            }
            else
            {
                template = fallback ?? throw new InvalidDataException($"No radio XML template for {file}.");
                target = resources.OverlayTarget(file, file);
            }
            if (!File.Exists(StationSnapshotPath(e, target)))
                throw new InvalidDataException($"Missing archived station XML for {file}.");
            missingLanguages.Add(target, template);
            xmlTargets.Add(target);
        }

        var renamed = ResolveCustomConflicts(tracks, resources, groups.Select(g => g.Bank).ToList(), log);
        string TargetName(BackupTrack track) => renamed.GetValueOrDefault(track, track.SoundName);
        var restoredNames = tracks.Where(track => !IsBankOnlyTrack(track))
            .Select(track => (track.SoundName, Target: TargetName(track))).Distinct()
            .ToLookup(pair => pair.SoundName, pair => pair.Target);
        
        var missing = tracks
            .Where(t => string.IsNullOrEmpty(t.Audio) || !File.Exists(Path.Combine(e.Folder, t.Audio)))
            .Select(t => t.SoundName)
            .ToList();

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "backup audio missing for: " + string.Join(", ", missing.Take(5)) + (missing.Count > 5 ? " …" : ""));
        }

        var referenceStations = xmlTargets.ToDictionary(path => path,
            path => LoadBackupStation(e, path, m.StationNumber, resources), StringComparer.OrdinalIgnoreCase);
        var archivedTracks = referenceStations
            .Where(pair => pair.Value is not null && File.Exists(StationSnapshotPath(e, pair.Key)))
            .ToDictionary(pair => pair.Key, pair => pair.Value!.ReadTracks().ToDictionary(track => track.SoundName),
                StringComparer.OrdinalIgnoreCase);
        var editorPath = m.EditorLanguage == "*"
            ? archivedTracks.Keys.OrderByDescending(path => LangCode(path).StartsWith("en", StringComparison.OrdinalIgnoreCase)).FirstOrDefault()
            : archivedTracks.Keys.FirstOrDefault(path => LangCode(path).Equals(m.EditorLanguage, StringComparison.OrdinalIgnoreCase));
        var editorBank = m.Variants.FirstOrDefault(variant => variant.Variant == m.Variant)?.BankName ?? m.BankName;
        var playbackOverrides = new Dictionary<BackupTrack, (bool Enabled, Dictionary<string, long>? Markers)>();
        foreach (var track in tracks.Where(t => !IsBankOnlyTrack(t)))
        {
            var sources = archivedTracks.Keys.Where(path => archivedTracks[path].ContainsKey(track.SoundName)).ToArray();
            if (m.EditorLanguage is not null)
            {
                if (!track.Bank.Equals(editorBank, StringComparison.OrdinalIgnoreCase)
                    || editorPath is null || !sources.Contains(editorPath, StringComparer.OrdinalIgnoreCase)) continue;
                sources = [editorPath];
            }
            if (sources.Length == 0) continue;

            var snapshots = sources.Select(path => referenceStations[path]!.GetMarkers(track.SoundName, track.SampleRate)).ToArray();
            var edits = track.Markers?.Where(pair => track.EditedMarkers is { } names
                ? names.Contains(pair.Key)
                : snapshots.All(snapshot => snapshot is null || !snapshot.TryGetValue(pair.Key, out var value) || value != pair.Value))
                .ToDictionary();
            playbackOverrides.Add(track, (sources.All(path => archivedTracks[path][track.SoundName].Enabled != track.Enabled), edits));
        }
        var metadataOverrides = new Dictionary<BackupTrack, (bool Title, bool Artist)>();
        foreach (var track in tracks.Where(t => t.Role is "default" or "custom" && !IsBankOnlyTrack(t)))
        {
            var snapshots = referenceStations.Values.Where(station => station is not null)
                .Select(station => station!.GetSampleMeta(track.SoundName)).Where(meta => meta.HasValue)
                .Select(meta => meta!.Value).ToArray();
            if (snapshots.Length == 0) continue;
            metadataOverrides[track] = (
                track.DisplayName is not null && !snapshots.Any(meta =>
                    string.Equals(meta.DisplayName, track.DisplayName, StringComparison.Ordinal)
                    || meta.DisplayName is null && track.DisplayName == track.SoundName),
                track.Artist is not null && !snapshots.Any(meta =>
                    string.Equals(meta.Artist ?? "", track.Artist, StringComparison.Ordinal)));
        }
        var newLocales = xmlTargets.Where(path => !archivedTracks.ContainsKey(path) && m.Languages.Count > 0
            && !m.Languages.Contains(LangCode(path), StringComparer.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var archivedStations = archivedTracks.Keys.OrderByDescending(path => LangCode(path).Equals("en", StringComparison.OrdinalIgnoreCase))
            .Select(path => referenceStations[path]!).ToArray();
        var previousDocuments = new Dictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);
        var radioDocuments = new Dictionary<string, RadioInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in xmlTargets)
        {
            var sourcePath = missingLanguages.GetValueOrDefault(path, path);
            var radio = RadioInfo.Load(sourcePath);
            if (fallback is null && missingLanguages.ContainsKey(path))
                radio.Document.Descendants("RadioStation").Where(node => (int?)node.Attribute("Number") != m.StationNumber).Remove();
            previousDocuments[path] = new XDocument(radio.Document);
            transaction.ExpectRadio(sourcePath, radio);
            var editor = radio.StationByNumber(m.StationNumber);
            if (archivedTracks.ContainsKey(path) && (editor is null || missingLanguages.ContainsKey(path)))
            {
                var saved = referenceStations[path]!.CopyStation();
                var current = radio.Document.Descendants("RadioStation").FirstOrDefault(node => (int?)node.Attribute("Number") == m.StationNumber);
                if (current is not null) current.ReplaceWith(saved);
                else
                {
                    var parent = radio.Document.Descendants("RadioStation").FirstOrDefault()?.Parent
                        ?? radio.Document.Descendants("RadioStations").FirstOrDefault()
                        ?? throw new InvalidDataException($"Missing RadioStation container in {path}.");
                    parent.Add(saved);
                }
                editor = radio.StationByNumber(m.StationNumber);
            }
            if (editor is not null)
            {
                var reference = referenceStations[path];
                if (newLocales.Contains(path))
                {
                    var localized = new RadioStationEditor(editor.CopyStation());
                    foreach (var track in tracks.Where(track => !IsBankOnlyTrack(track)))
                    {
                        if (localized.GetSampleMeta(track.SoundName) is not null) continue;
                        if (reference?.GetSampleMeta(track.SoundName) is not null)
                            localized.RestoreTrackFrom(reference, track.SoundName);
                        else if (archivedStations.FirstOrDefault(source => source.GetSampleMeta(track.SoundName) is not null) is { } source)
                            localized.RestoreTrackFrom(source, track.SoundName);
                    }
                    referenceStations[path] = reference = localized;
                    archivedTracks[path] = localized.ReadTracks().ToDictionary(track => track.SoundName);
                }
                foreach (var track in tracks.Where(t => !IsBankOnlyTrack(t)))
                {
                    var restored = reference is not null && editor.RestoreTrackFrom(reference, track.SoundName, TargetName(track));
                    if (!restored && track.Role != "custom" && editor.GetSampleMeta(track.SoundName) is null)
                    {
                        throw new InvalidDataException($"Original XML metadata for {track.SoundName} is missing from the backup and {Path.GetFileName(path)}.");
                    }
                }
                if (archivedTracks.ContainsKey(path))
                    editor.RestorePlaylistOrderFrom(reference!, restoredNames);
                if (tracks.Any(t => t.Role == "custom") && editor.ReadTracks().Count == 0)
                {
                    var template = reference?.ReadTracks().FirstOrDefault();
                    if (template is null || !editor.RestoreTrackFrom(reference!, template.SoundName))
                    {
                        throw new InvalidDataException($"No XML track template is available for {Path.GetFileName(path)}.");
                    }
                }
            }
            radioDocuments.Add(path, radio);
        }

        var idsByBank = new Dictionary<string, HashSet<ulong>?>(StringComparer.OrdinalIgnoreCase);
        var removedByBank = new Dictionary<string, HashSet<ulong>>(StringComparer.OrdinalIgnoreCase);
        var audioByTrack = new Dictionary<BackupTrack, (long Frames, int Rate)>();

        foreach (var (bank, bankPath, target, missingBank, bankTracks) in bankPaths)
        {
            HashSet<ulong> previousIds = missingBank ? [] : FevBank.ReadCompleteStblIdsFromFile(bankPath)
                ?? throw new InvalidDataException($"Could not read track IDs from {bankPath}.");
            if (!missingBank && bankTracks.Count == 0 && previousIds.Count == 0)
                continue;

            var buildItems = bankTracks
                .Select(t => new BuildItem(
                    TargetName(t),
                    IsNewCustom: t.Role == "custom",
                    SourcePath: Path.Combine(e.Folder, t.Audio),
                    DisplayName: t.DisplayName,
                    Artist: t.Artist,
                    GainDb: t.GainDb,
                    Enabled: t.Enabled,
                    Markers: t.Markers,
                    IsReplacement: t.Role == "replacement" || t.Role == "default",
                    MarkerSampleRate: t.SampleRate,
                    Normalization: t.Normalization,
                    BankId: renamed.ContainsKey(t) ? null : t.BankId))
                .ToList();

            if (missingBank && File.Exists(target)) throw new IOException($"Bank appeared during restore: {target}");
            var staged = transaction.Stage(target);
            IReadOnlyList<AddedSample> added = [];
            var original = bankTracks.Count == 0 ? (missingBank ? bankPath : resources.OriginalPath(bankPath)) : null;
            if (original is not null && FevBank.ReadCompleteStblIdsFromFile(original) is { Count: 0 })
            {
                Atomic.Copy(original, staged);
                BackupService.ValidateBank(staged, original);
            }
            else
            {
                added = await BankBuildService.BuildToStageAsync(bankPath, staged, buildItems, settings, log, null,
                        Log.IsVerbose, useBackupSources: true)
                    .ConfigureAwait(false);
            }

            var samples = added.ToDictionary(sample => sample.SoundName);
            foreach (var track in bankTracks)
            {
                audioByTrack[track] = samples.TryGetValue(TargetName(track), out var sample)
                    ? (sample.Frames, sample.SampleRate) : (track.SampleLength, track.SampleRate);
            }

            var stagedIds = FevBank.ReadCompleteStblIdsFromFile(staged);
            if (stagedIds is null || stagedIds.Count != bankTracks.Count
                || !stagedIds.SetEquals(buildItems.Select(item => item.BankId ?? Lookup.SoundNameToId(item.SoundName))))
                throw new InvalidDataException($"Restored track IDs differ from the backup for {bank}.");
            idsByBank.Add(bank, stagedIds);
            previousIds.ExceptWith(stagedIds);
            removedByBank.Add(bank, previousIds);
        }
        
        var langs = 0;
        var restoredBanks = idsByBank.Count;
        foreach (var path in xmlTargets)
        {
            var radio = radioDocuments[path];
            var editor = radio.StationByNumber(m.StationNumber);

            if (editor is null)
            {
                log?.Invoke($"restore xml: station not found ({LangCode(Path.GetFileName(path))})");
                continue;
            }

            foreach (var (bank, _, _, _, bankTracks) in bankPaths)
            {
                if (bankTracks.Count == 0)
                {
                    var reference = referenceStations[path];
                    if (reference?.TrackBankNames().Contains(bank, StringComparer.OrdinalIgnoreCase) == true) editor.RegisterBank(bank);
                    else editor.UnregisterBank(bank);
                    continue;
                }
                editor.RegisterBank(bank);
                var snapshot = archivedTracks.GetValueOrDefault(path);
                var applyEditorChanges = m.EditorLanguage is null or "*"
                    || m.EditorLanguage.Equals(LangCode(path), StringComparison.OrdinalIgnoreCase);

                foreach (var t in bankTracks.Where(t => !IsBankOnlyTrack(t)))
                {
                    var name = TargetName(t);
                    var (frames, sampleRate) = audioByTrack[t];

                    if (t.Role == "custom" && snapshot?.ContainsKey(t.SoundName) != true)
                    {
                        editor.AddCustom(name, frames, sampleRate, t.DisplayName, t.Artist);
                    }
                    else
                    {
                        editor.RestoreSharedTiming(name, frames, sampleRate, t.Role == "replacement");
                        if (t.Role == "default" && referenceStations[path] is { } original) editor.RestoreTempoFrom(original, name);
                        if (metadataOverrides.TryGetValue(t, out var changed))
                        {
                            editor.SetSampleMeta(name, changed.Title ? t.DisplayName : null,
                                changed.Artist ? t.Artist : null, clearMissingArtist: changed.Artist);
                        }
                        else if (!newLocales.Contains(path) || snapshot?.ContainsKey(t.SoundName) != true)
                            editor.SetSampleMeta(name, t.DisplayName, t.Artist, clearMissingArtist: t.Role == "replacement");
                    }
                }

                foreach (var t in bankTracks.Where(t => !IsBankOnlyTrack(t)))
                {
                    var saved = snapshot?.GetValueOrDefault(t.SoundName);
                    var overrides = playbackOverrides.GetValueOrDefault(t);
                    var markers = saved is null ? t.Markers : applyEditorChanges ? overrides.Markers : null;
                    if (markers is { Count: > 0 })
                    {
                        editor.SetMarkers(TargetName(t), markers, t.SampleRate, preserveExplicit: true);
                    }
                    if (saved is null || applyEditorChanges && overrides.Enabled)
                        editor.SetEnabled(TargetName(t), t.Enabled);
                }
            }

            var bankIds = resources.ReadStationIds(editor, idsByBank, log)
                ?? throw new InvalidDataException($"Could not verify station playlists in {path}.");
            editor.ReconcileTracks(bankIds, Lookup.SoundNameToId, log);
        }

        foreach (var (path, radio) in radioDocuments)
        {
            var prior = previousDocuments[path].Descendants("RadioStation")
                .FirstOrDefault(node => (int?)node.Attribute("Number") == m.StationNumber);
            var before = prior is null ? null : new RadioStationEditor(prior);
            var after = radio.StationByNumber(m.StationNumber);
            foreach (var (bank, _, _, _, bankTracks) in bankPaths)
            {
                foreach (var consumer in radio.StationsForBank(bank, m.StationNumber))
                {
                    foreach (var track in bankTracks.Where(track => !IsBankOnlyTrack(track)))
                    {
                        var name = TargetName(track);
                        var (frames, rate) = audioByTrack[track];
                        if (!consumer.RestoreSharedTiming(name, frames, rate, track.Role == "replacement")) continue;
                        var oldMarkers = before?.GetMarkers(name, rate);
                        if (oldMarkers is null || after?.GetMarkers(name, rate) is not { } markers) continue;
                        var changed = markers.Where(pair => !oldMarkers.TryGetValue(pair.Key, out var old) || old != pair.Value)
                            .ToDictionary();
                        if (changed.Count > 0) consumer.SetMarkers(name, changed, rate);
                    }
                    if (removedByBank.TryGetValue(bank, out var removed) && removed.Count > 0
                        && resources.ReadStationIds(consumer, idsByBank, log) is { } union)
                        consumer.ReconcileTracks(union, Lookup.SoundNameToId, log, removed);
                }
            }
            if (missingLanguages.TryGetValue(path, out var template))
            {
                if (File.Exists(path)) throw new IOException($"Radio XML appeared during restore: {path}");
                transaction.StageRadio(radio, template, path, m.StationNumber);
            }
            else
            {
                if (XNode.DeepEquals(previousDocuments[path], radio.Document)) continue;
                transaction.StageRadio(radio, path, resources.WritePath(path), m.StationNumber);
            }
            langs++;
        }

        resources.VerifySelection(gamePath);
        transaction.Commit();
        log?.Invoke($"restored {restoredBanks} bank(s), {langs} language file(s)");
        return (restoredBanks, langs);
    }

    private static bool IsBankOnlyTrack(BackupTrack track) => track.BankId is { } id
        && track.SoundName.StartsWith("sound_", StringComparison.Ordinal)
        && id != Lookup.SoundNameToId(track.SoundName);

    private static RadioStationEditor? LoadBackupStation(BackupEntry backup, string xmlPath, int stationNumber, GameScanner.RadioResources resources)
    {
        var snapshot = StationSnapshotPath(backup, xmlPath);
        if (File.Exists(snapshot))
        {
            var station = RadioInfo.ParseElement(File.ReadAllText(snapshot));
            if (station.Name != "RadioStation" || (int?) station.Attribute("Number") != stationNumber)
            {
                throw new InvalidDataException($"Invalid station XML snapshot: {Path.GetFileName(snapshot)}");
            }
            return new RadioStationEditor(station);
        }
        var original = resources.OriginalPath(xmlPath);
        return File.Exists(original) ? RadioInfo.Load(original).StationByNumber(stationNumber) : null;
    }

    private static string TemplatePath(string folder, string logical) => Path.Combine(folder, "templates", logical);

    private static string StationSnapshotPath(BackupEntry backup, string xmlPath) =>
        Path.Combine(backup.Folder, "xml", LangCode(xmlPath) + ".xml");

    private static List<(string Bank, List<BackupTrack> Tracks)> GroupByBank(BackupManifest m, List<BackupTrack> tracks, bool includeEmpty)
    {
        var fallback = !string.IsNullOrEmpty(m.BankName)
            ? m.BankName
            : m.Variants.FirstOrDefault()?.BankName ?? "";

        var byBank = new Dictionary<string, List<BackupTrack>>(StringComparer.Ordinal);

        foreach (var v in m.Variants)
        {
            if (!string.IsNullOrEmpty(v.BankName))
            {
                byBank.TryAdd(v.BankName, []);
            }
        }

        foreach (var t in tracks)
        {
            var bank = !string.IsNullOrEmpty(t.Bank) ? t.Bank : fallback;

            if (string.IsNullOrEmpty(bank))
            {
                continue;
            }

            if (!byBank.TryGetValue(bank, out var list))
            {
                byBank[bank] = list = [];
            }

            list.Add(t);
        }

        return byBank
            .Where(kv => includeEmpty || kv.Value.Count > 0)
            .Select(kv => (kv.Key, kv.Value))
            .ToList();
    }

    private static Dictionary<BackupTrack, string> ResolveCustomConflicts(List<BackupTrack> tracks, GameScanner.RadioResources resources,
        IReadOnlyCollection<string> restoredBanks, Action<string>? log)
    {
        var occupied = CollectOccupiedCustomNames(resources, excludeBankNames: restoredBanks);
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        var renamed = new Dictionary<BackupTrack, string>();

        var seq = occupied.Count == 0
            ? 0
            : occupied.Max(ExtractSeq) + 1;

        foreach (var t in tracks)
        {
            if (t.Role != "custom")
            {
                continue;
            }

            if (!occupied.Contains(t.SoundName) && assigned.Add(t.SoundName))
            {
                continue;
            }

            var original = t.SoundName;
            string newName;
            do
            {
                newName = Naming.MakeSoundName(seq++);
            }
            while (occupied.Contains(newName) || !assigned.Add(newName));

            renamed.Add(t, newName);
            log?.Invoke($"restore: custom {original} renamed to {newName} (conflict)");
        }
        return renamed;
    }

    private static int ExtractSeq(string soundName)
    {
        if (!soundName.StartsWith(Naming.CustomPrefix, StringComparison.Ordinal))
        {
            return -1;
        }

        return int.TryParse(soundName[Naming.CustomPrefix.Length..], out var n) ? n : -1;
    }

    private static List<BackupTrack> LoadLegacyTracks(BackupEntry e, BackupManifest m, Action<string>? log)
    {
        var result = new List<BackupTrack>();

        var xmlDir = Path.Combine(e.Folder, "xml");
        string[] xmlFiles;
        try
        {
            xmlFiles = Directory.Exists(xmlDir) ? Directory.GetFiles(xmlDir) : Array.Empty<string>();
        }
        catch
        {
            return result;
        }

        if (xmlFiles.Length == 0)
        {
            return result;
        }

        var refFile = xmlFiles
            .OrderBy(f => string.Equals(Path.GetFileName(f), "en.xml", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .First();

        XElement stationNode;
        try
        {
            stationNode = RadioInfo.ParseElement(File.ReadAllText(refFile));
        }
        catch (Exception ex)
        {
            log?.Invoke($"restore legacy: bad ref xml: {ex.Message}");
            return result;
        }

        var trackList = stationNode.Elements("SampleList")
            .FirstOrDefault(sl => (string?) sl.Attribute("Type") == "Track");

        if (trackList is null)
        {
            log?.Invoke("restore legacy: no Track SampleList in ref xml");
            return result;
        }

        var freeRoam = stationNode.Elements("PlayList")
            .FirstOrDefault(pl => (string?) pl.Attribute("Type") == "FreeRoam");
        var live = freeRoam is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : freeRoam.Elements("Entry").Select(en => (string?) en.Attribute("Name")).Where(n => n is not null).ToHashSet()!;

        var variant = m.Variants.FirstOrDefault();
        var legacyBankPath = variant is null ? null : Path.Combine(e.Folder, "banks", variant.BankFile);

        var audioDir = Path.Combine(e.Folder, "audio");
        Directory.CreateDirectory(audioDir);
        foreach (var stale in Directory.GetFiles(audioDir, "*.fsb"))
        {
            try { File.Delete(stale); } catch { }
        }

        var key = 0;
        foreach (var s in trackList.Elements("Sample"))
        {
            var sn = (string?) s.Attribute("SoundName");
            if (string.IsNullOrEmpty(sn))
            {
                continue;
            }

            var isCustom = sn!.StartsWith(Naming.CustomPrefix, StringComparison.Ordinal);
            var isReplaced = (string?) s.Attribute("Replaced") == "true";
            var role = isCustom ? "custom" : isReplaced ? "replacement" : "default";

            var rel = $"audio/{key}.fsb";
            var abs = Path.Combine(e.Folder, rel);

            if (!File.Exists(abs))
            {
                if (legacyBankPath is null || !File.Exists(legacyBankPath))
                {
                    log?.Invoke($"restore legacy: bank file missing, skip {sn}");
                    continue;
                }

                try
                {
                    var bytes = TrackPack.ExtractSampleFsbBySoundName(legacyBankPath, sn);
                    File.WriteAllBytes(abs, bytes);
                }
                catch (Exception ex)
                {
                    log?.Invoke($"restore legacy: extract failed {sn}: {ex.Message}");
                    continue;
                }
            }

            var markers = RadioStationEditor.ReadMarkers(s);

            result.Add(new BackupTrack
            {
                SoundName = sn,
                Role = role,
                DisplayName = (string?) s.Attribute("DisplayName"),
                Artist = (string?) s.Attribute("Artist"),
                SampleLength = (long?) s.Attribute("SampleLength") ?? 0,
                SampleRate = (int?) s.Attribute("SampleRate") ?? 0,
                Enabled = live.Contains(sn),
                Markers = markers is { Count: > 0 } ? new Dictionary<string, long>(markers) : null,
                Audio = rel,
            });
            key++;
        }

        return result;
    }

    public static void Delete(BackupEntry e)
    {
        try
        {
            if (Directory.Exists(e.Folder))
            {
                Directory.Delete(e.Folder, recursive: true);
            }
        }
        catch
        {
        }
    }

    public static string LangCode(string fileName)
    {
        var logical = GameScanner.LogicalFileName(fileName);
        return logical.StartsWith("RadioInfo_", StringComparison.OrdinalIgnoreCase)
            && logical.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
            ? logical[10..^4] : Path.GetFileNameWithoutExtension(logical);
    }

    internal static string GameLabel(string gamePath, GameScanner.RadioResources resources)
    {
        var installation = GameScanner.InstallationRoot(gamePath);
        var version = GameScanner.DetectVersion(installation);
        if (version > 0)
        {
            return $"FH{version}";
        }

        var exe = GameScanner.FindExe(installation);

        if (exe is not null)
        {
            var digits = new string(Path.GetFileNameWithoutExtension(exe).Where(char.IsDigit).ToArray());

            if (digits.Length > 0)
            {
                return "FH" + digits;
            }
        }

        var bank = resources.Banks.FirstOrDefault();
        var path = bank is null ? null : resources.BankPath(bank);

        return path is not null && GameScanner.LogicalFileName(path).EndsWith(".assets.bank", StringComparison.OrdinalIgnoreCase)
            ? "FH5/6" : "FH4";
    }

    private static string Sanitize(string s)
    {
        var clean = new string(s.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');

        if (string.IsNullOrEmpty(clean))
        {
            return "backup";
        }

        return clean.Length > 40 ? clean[..40] : clean;
    }
}
