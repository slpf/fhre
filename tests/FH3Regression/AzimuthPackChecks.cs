using System.Xml.Linq;
using FH6RB.Core;
using FH6RB.Services;
using FH6RB.ViewModels;
using static TestSupport;

internal static class AzimuthPackChecks
{
    public static async Task RunAsync(string root)
    {
        var audio = Path.Combine(root, "azimuth-pack.wav");
        WriteWave(audio);
        var empty = Path.Combine(root, "azimuth-pack.empty.bank");
        UwpBuildChecks.WriteTemplate(empty);
        var encoded = Path.Combine(root, "azimuth-pack.seed.bank");
        await BankBuildService.BuildToFileAsync(empty, encoded,
            [new BuildItem("AUDIT_NATIVE", true, audio, "Original & title", "Original artist", null, true),
             new BuildItem("AUDIT_KEEP", true, audio, "Keep original", "Keep artist", null, true)],
            new AppSettings { LoudnessNormalize = false });
        var frames = FevBank.ReadTrackInfoFromFile(encoded).First().Frames;
        await CheckShuffleRestoreAsync(root, encoded, frames);
        await CheckMarkerResetAsync(root, encoded, frames);
        await CheckOverlayBackupAsync(root, empty, encoded, frames);
        await CheckBorrowedStationRestoreAsync(root, empty, encoded, frames);
        await CheckEmptyVariantAndLocalPlaybackAsync(root, empty, encoded, audio, frames);
        var fixtures = new Dictionary<int, (string Game, string Bank, string Xml)>();
        foreach (var version in new[] { 2, 3 })
        {
            var game = Path.Combine(root, "azimuth-pack-FH" + version);
            Directory.CreateDirectory(game);
            File.WriteAllBytes(Path.Combine(game, "forza_durango_release_final.exe"), []);
            File.WriteAllText(Path.Combine(game, "AppxManifest.xml"),
                SyntheticChecks.XboxManifest.Replace("Opus", version == 2 ? "Anthem" : "Opus", StringComparison.Ordinal));
            var bankName = version == 2 ? "HZ2_MX_Radio_01_Tracks" : "R1_Tracks";
            var bank = Path.Combine(game, bankName + ".bank");
            File.Copy(encoded, bank);
            var xml = Path.Combine(game, "RadioInfo_EN.xml");
            WriteRadio(xml, version, bankName, frames);
            fixtures.Add(version, (game, bank, xml));
        }
        var rawInfo = AudioBuildValidation.Inspect(audio);
        var rawMarkers = new Dictionary<string, long>
        {
            ["TrackStart"] = 0, ["End"] = rawInfo.Frames - 1, ["DJDrop"] = -1,
            ["DJStart"] = 88200, ["PostDrop"] = 44100
        };
        foreach (var sourceVersion in new[] { 2, 3 })
        {
            var source = fixtures[sourceVersion];
            var native = BankReader.ReadTracks(source.Bank, RadioInfo.Load(source.Xml), 1).Tracks.First();
            var archive = Path.Combine(root, $"FH{sourceVersion}-roundtrip.fhre");
            await TrackPack.ExportAsync(archive, Path.GetFileNameWithoutExtension(source.Bank), source.Bank,
                [new ExportItem(null, 0, native.DisplayName, native.Artist, native.SampleLength, native.SampleRate, null, true,
                    "default", native.Markers!.ToDictionary()),
                 new ExportItem(audio, -1, "Imported & <title> --", null, rawInfo.Frames, rawInfo.SampleRate, -3, false,
                    "custom", rawMarkers, new(false))], null, null, default);
            var pack = TrackPack.Load(archive);
            try
            {
                Check(pack.Manifest.Tracks.Count == 2 && pack.Manifest.Tracks[1].Normalization == new NormalizationOverride(false)
                    && pack.Manifest.Tracks[1].GainDb == -3 && !pack.Manifest.Tracks[1].Enabled,
                    "Export/import lost raw audio processing settings or inactive state.");
                var fsbPath = Path.Combine(pack.Dir, pack.Manifest.Tracks[0].File);
                Check(File.ReadAllBytes(fsbPath).SequenceEqual(TrackPack.ExtractSampleFsb(source.Bank, 0)),
                    "Export changed the native encoded FSB.");
                foreach (var targetVersion in new[] { 2, 3 })
                {
                    var target = fixtures[targetVersion];
                    var main = CreateVm(target.Game, "RadioInfo_EN.xml");
                    try
                    {
                        Set(main, "_nextSeq", 7000);
                        var radio = RadioInfo.Load(target.Xml);
                        var originalTracks = BankReader.ReadTracks(target.Bank, radio, 1).Tracks;
                        var existing = new TrackItemViewModel(originalTracks.First());
                        main.StageImportedReplace(existing, pack, pack.Manifest.Tracks[1]);
                        var additions = pack.Manifest.Tracks.Select(t => main.StageImportedAdd(pack, t)).ToArray();
                        Check(additions.All(t => t.UsesMilliseconds == (targetVersion == 2) && t.UsesTrackBreakDown)
                            && additions[1].Markers!["TrackBreakDown"] == 48000 && additions[1].Markers!["DJStart"] == 96000
                            && additions[1].Markers!["DJDrop"] == -1 && !additions[1].Enabled,
                            $"FH{sourceVersion} -> FH{targetVersion}: native profile, resampling or inactive state changed.");
                        var items = new[] { existing }.Concat(additions).Select(t => new BuildItem(t.SoundName, t.IsCustom,
                            t.FileSource, t.Title, t.Artist, t.GainDb, t.Enabled, t.Markers, t.IsReplacing,
                            MarkerSampleRate: t.SampleRate, Normalization: t.Normalization, BankId: t.BankId)).ToList();
                        items.Add(Item(originalTracks.Single(t => t.SoundName == "AUDIT_KEEP")));
                        var output = Path.Combine(root, $"FH{sourceVersion}-to-FH{targetVersion}.bank");
                        var added = await BankBuildService.BuildToFileAsync(target.Bank, output, items,
                            new AppSettings { LoudnessNormalize = true, TargetLufs = -30, VorbisQuality = 40 });
                        var state = BankState(output);
                        var original = BankState(source.Bank)[Lookup.SoundNameToId("AUDIT_NATIVE")];
                        Check(state[Lookup.SoundNameToId(additions[0].SoundName)] == original,
                            "Import re-encoded an already compatible FSB or reapplied global audio settings.");
                        Apply(radio, main.SelectedStation!, Path.GetFileNameWithoutExtension(target.Bank), added, items);
                        var saved = Path.Combine(root, $"FH{sourceVersion}-to-FH{targetVersion}.xml");
                        radio.Save(saved);
                        var editor = RadioInfo.Load(saved).StationByNumber(1)!;
                        var replacement = editor.GetSampleMeta(existing.SoundName)!.Value;
                        Check(replacement.DisplayName == "Imported & <title> --" && string.IsNullOrEmpty(replacement.Artist),
                            $"FH{sourceVersion} -> FH{targetVersion}: replacement retained the original artist instead of empty metadata.");
                        var imported = editor.ReadTracks().Single(t => t.SoundName == additions[1].SoundName);
                        Check(!imported.Enabled && imported.DisplayName == "Imported & <title> --" && string.IsNullOrEmpty(imported.Artist),
                            "Roundtrip changed metadata escaping or enabled state.");
                        var markers = editor.GetMarkers(imported.SoundName)!;
                        Check(markers["TrackBreakDown"] == (targetVersion == 2 ? 1000 : 48000)
                            && markers["DJStart"] == (targetVersion == 2 ? 2000 : 96000) && markers["DJDrop"] == -1
                            && !markers.ContainsKey("PostDrop"), "Committed markers used the wrong XML schema or time units.");
                        var rebuilt = BankReader.ReadTracks(output, RadioInfo.Load(saved), 1);
                        Check(rebuilt.Error is null && rebuilt.Tracks.Count == 4
                            && rebuilt.Tracks.All(t => !t.SoundName.StartsWith("sound_", StringComparison.Ordinal)),
                            "Imported STBL identities no longer match XML metadata.");
                        await CheckBackupsAsync(target.Game, target.Bank, target.Xml, output, saved, root, targetVersion);
                    }
                    finally { ReleaseVm(main); }
                }
            }
            finally { DeleteDirectory(pack.Dir, Path.Combine(AppPaths.TempBase, "import")); }
        }
        Console.WriteLine("Verified FH2/FH3 Azimuth pack and backup roundtrips in both directions: raw and FSB audio, replacement/addition, localized metadata, native units, disabled tracks and encoded byte identity.");
    }

    private static async Task CheckMarkerResetAsync(string root, string encoded, long frames)
    {
        const string bankName = "R1_Tracks";
        const string name = "AUDIT_NATIVE";
        var game = Directory.CreateDirectory(Path.Combine(root, "marker-reset")).FullName;
        var bank = Path.Combine(game, bankName + ".bank");
        File.Copy(encoded, bank);
        var en = Path.Combine(game, "RadioInfo_EN.xml");
        var fr = Path.Combine(game, "RadioInfo_FR.xml");
        WriteRadio(en, 3, bankName, frames);
        var radio = RadioInfo.Load(en);
        radio.StationByNumber(1)!.ApplyReplacement(name, frames, 48000);
        radio.StationByNumber(1)!.SetMarkers(name, new Dictionary<string, long> { ["DJDrop"] = 1234 });
        radio.Save(en);
        var sample = radio.Document.Descendants("Sample").Single(s => (string?)s.Attribute("SoundName") == name);
        sample.Attribute("DJDrop")!.Remove();
        sample.Add(new XElement("Marker", new XAttribute("Name", "DJDrop"), new XAttribute("Position", 5678)));
        radio.Save(fr);
        var vm = CreateVm(game, Path.GetFileName(en));
        var defaults = MarkerDefaults.Snapshot();
        try
        {
            MarkerDefaults.Apply(new Dictionary<string, string> { ["DJDrop"] = "", ["DJStart"] = "", ["TrackStart"] = "321s" });
            var station = vm.SelectedStation!;
            Set(vm, "_loadedBankPath", bank);
            Set(vm, "_loadedSelection", (vm.SelectedLanguage!, station.Number, vm.SelectedVariant!));
            for (var pass = 0; pass < 3; pass++)
            {
                if (pass == 2) MarkerDefaults.Apply(defaults.Keys.ToDictionary(key => key, _ => MarkerDefaults.Off));
                var reference = GameScanner.RadioInfoPathByFile(game, Path.GetFileName(en))!;
                vm.Tracks.Clear();
                foreach (var track in BankReader.ReadTracks(bank, RadioInfo.Load(reference), 1).Tracks)
                    vm.Tracks.Add(new TrackItemViewModel(track));
                vm.ResetAllCustomMarkers();
                var reset = vm.Tracks.Single(track => track.SoundName == name);
                var editor = new EditWindowViewModel(reset);
                Check(editor.AllMarkers.Single(field => field.Name == "DJDrop").IsOff, "Reset left DJDrop enabled in the editor.");
                editor.Apply(reset);
                var resources = typeof(GameScanner).GetMethod("ReadRadioResources",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [game]);
                await (Task)Method("BuildGameFilesAsync").Invoke(vm, [game, station, bankName, bank, reference,
                    new[] { Path.GetFileName(fr) }, resources, vm.Tracks.Select(track => track.CreateBuildItem()).ToList(),
                    vm.Settings, (Action<string>)(_ => { }), CancellationToken.None, null])!;
                foreach (var file in new[] { en, fr })
                {
                    var path = GameScanner.RadioInfoPathByFile(game, Path.GetFileName(file))!;
                    var saved = RadioInfo.Load(path);
                    var markers = BankReader.ReadTracks(bank, saved, 1).Tracks.Single(track => track.SoundName == name).Markers!;
                    var row = saved.Document.Descendants("Sample").Single(s => (string?)s.Attribute("SoundName") == name);
                    Check((long?)row.Attribute("DJStart") == -1, "The XML retained the previous DJStart attribute.");
                    Check(markers["DJDrop"] == -1 && markers["DJStart"] == -1 && markers["StingerStart"] == -1
                        && markers["TrackStart"] == (pass == 2 ? -1 : 321), "Build did not preserve disabled and configured defaults in " + path);
                    if (pass == 0 && file == fr)
                    {
                        row.SetAttributeValue("DJDrop", 999);
                        row.SetAttributeValue("StingerStart", 345);
                        saved.Save(path);
                    }
                    if (pass == 1 && file == fr)
                        Check((long?)row.Attribute("DJDrop") == -1 && (long?)row.Attribute("StingerStart") == -1,
                            "Reset did not synchronize the duplicate and derived XML markers.");
                }
            }

            var pending = vm.Tracks.Single(t => t.SoundName == name);
            pending.StageReplacement(Path.Combine(root, "azimuth-pack.wav"), "Pending", null, 0, resetMarkers: true);
            MarkerDefaults.Apply(new Dictionary<string, string> { ["TrackStart"] = "321s" });
            var exported = (ExportItem)Method("CreateExportItem").Invoke(null, [pending])!;
            var archive = Path.Combine(root, "pending-reset.fhre");
            await TrackPack.ExportAsync(archive, bankName, bank, [exported], null, null, default);
            var sources = vm.Tracks.Select(t => (BackupTrackSource)typeof(TrackItemViewModel)
                .GetMethod("CreateBackupSource", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(t, null)!).ToArray();
            var backup = StationBackupService.Create("pending-markers", game, station, "Tracks", sources);
            try
            {
                MarkerDefaults.Reset();
                var pack = TrackPack.Load(archive);
                try
                {
                    vm.StageImportedReplace(pending, pack, pack.Manifest.Tracks.Single());
                    Check(pending.SampleRate == 48000 && pending.SampleLength > 0 &&
                        pending.Markers!["DJDrop"] == -1 && pending.Markers["TrackStart"] == 321,
                        "Exporting before Build lost the selected marker defaults.");
                }
                finally { DeleteDirectory(pack.Dir, Path.Combine(AppPaths.TempBase, "import")); }
                await StationBackupService.RestoreAsync(backup, game, vm.Settings);
                foreach (var file in new[] { en, fr })
                {
                    var restored = RadioInfo.Load(GameScanner.RadioInfoPathByFile(game, Path.GetFileName(file))!);
                    var markers = restored.StationByNumber(1)!.GetMarkers(name, 48000)!;
                    Check(markers["DJDrop"] == -1 && markers["TrackStart"] == 321,
                        "Manual backup before Build restored the old marker positions.");
                }
            }
            finally { StationBackupService.Delete(backup); }
        }
        finally { MarkerDefaults.Apply(defaults); ReleaseVm(vm); }
    }

    private static async Task CheckShuffleRestoreAsync(string root, string encoded, long frames)
    {
        var game = Directory.CreateDirectory(Path.Combine(root, "shuffle-restore-FH2")).FullName;
        const string bankName = "HZ2_MX_Radio_01_Tracks";
        var bank = Path.Combine(game, bankName + ".bank");
        File.Copy(encoded, bank);
        var en = Path.Combine(game, "RadioInfo_EN.xml");
        var fr = Path.Combine(game, "RadioInfo_FR.xml");
        WriteRadio(en, 2, bankName, frames);
        var doc = XDocument.Load(en);
        var other = XElement.Parse("""
            <RadioStation Number="2" Name="Other"><Playlist Type="FreeroamTracks">
              <!--  <Entry SoundName='Quiet' DisplayName='R&B'/>  -->
            </Playlist></RadioStation>
            """);
        doc.Descendants("RadioStation").Single().AddAfterSelf(other);
        doc.Save(en);
        var list = doc.Descendants("Playlist").First();
        list.ReplaceNodes(list.Nodes().Reverse().ToArray());
        doc.Save(fr);
        var vm = CreateVm(game, Path.GetFileName(en));
        try
        {
            var station = RadioCatalog.Build(game, RadioInfo.Load(en)).Single(s => s.Number == 1);
            var tracks = BankReader.ReadTracks(bank, RadioInfo.Load(en), 1).Tracks.Select(Item).ToList();
            var resources = typeof(GameScanner).GetMethod("ReadRadioResources",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [game]);
            await (Task)Method("BuildGameFilesAsync").Invoke(vm, [game, station, bankName, bank, en,
                new[] { Path.GetFileName(fr) }, resources, tracks, vm.Settings, (Action<string>)(_ => { }), CancellationToken.None, null])!;
            string Effective(string path) => GameScanner.RadioInfoPathByFile(game, Path.GetFileName(path))!;
            Check(PlaylistOrder(Effective(en), 2).Take(2).SequenceEqual(PlaylistOrder(Effective(fr), 2).Take(2)),
                "The build did not publish the shuffled order.");
            foreach (var path in new[] { en, fr })
                Check(XNode.DeepEquals(other, XDocument.Load(Effective(path)).Descendants("RadioStation").Last()),
                    "Publishing a shuffle modified a neighboring station.");
            BackupService.RestoreStation(game, station);
            Check(Effective(en) == en && Effective(fr) == fr, "Restoring a shuffle left an unnecessary XML override.");
        }
        finally { ReleaseVm(vm); }
    }

    private static async Task CheckBackupsAsync(string game, string bank, string xml, string builtBank, string builtXml,
        string root, int version)
    {
        var originalBank = File.ReadAllBytes(bank);
        var originalXml = File.ReadAllBytes(xml);
        var french = Path.Combine(game, "RadioInfo_FR.xml");
        BackupEntry? backup = null;
        try
        {
            File.Copy(builtBank, bank, overwrite: true);
            File.Copy(builtXml, xml, overwrite: true);
            File.Copy(xml, french);
            var localized = RadioInfo.Load(french);
            localized.StationByNumber(1)!.SetSampleMeta("AUDIT_KEEP", "Localized & <title> --", "Localized artist");
            localized.Save(french);
            foreach (var path in new[] { xml, french })
            {
                var doc = XDocument.Load(path);
                var lists = doc.Descendants(version == 2 ? "Playlist" : "PlayList").ToArray();
                var list = path == xml ? lists[0] : lists[1];
                list.ReplaceNodes(list.Nodes().Reverse().ToArray());
                if (version == 2)
                    lists[1].Elements("Entry").Single(e => (string?)e.Attribute("SoundName") == "AUDIT_KEEP").SetAttributeValue("DJDrop", 618);
                else
                    doc.Descendants("Sample").Single(e => (string?)e.Attribute("SoundName") == "AUDIT_KEEP").SetAttributeValue("StingerStart", 6789);
                doc.Save(path);
            }
            var radio = RadioInfo.Load(xml);
            var station = RadioCatalog.Build(game, radio).Single();
            var read = BankReader.ReadTracks(bank, radio, 1).Tracks;
            var sources = read.Select(t => new BackupTrackSource(t.SoundName, t.Origin == TrackOrigin.Custom, false,
                t.Replaced, null, null, t.SubIndex, t.DisplayName, t.Artist, t.SampleLength, t.SampleRate, null,
                t.Enabled, t.Markers!.ToDictionary(), BankId: t.BankId)).ToArray();
            var state = BankState(bank);
            backup = StationBackupService.Create("Azimuth-audit-" + Guid.NewGuid().ToString("N"), game, station, "Tracks", sources);
            Check(backup.Manifest.GameLabel == $"FH{version}" && StationBackupService.Matches(backup.Manifest, game, station),
                "Manual backup was assigned to the wrong Azimuth game.");
            foreach (var path in new[] { xml, french })
            {
                var changed = RadioInfo.Load(path);
                changed.StationByNumber(1)!.SetSampleMeta("AUDIT_NATIVE", "Damaged", "Wrong artist");
                changed.StationByNumber(1)!.SetSampleMeta("AUDIT_KEEP", "Damaged", "Wrong artist");
                changed.Save(path);
            }
            var result = await StationBackupService.RestoreAsync(backup, game,
                new AppSettings { LoudnessNormalize = true, TargetLufs = -30, VorbisQuality = 30 });
            Check(result.Banks == 1 && result.Langs == 2, "Manual backup restore lost a bank or localization.");
            var restored = BankState(GameScanner.BankPath(game, station.BankName("Tracks"))!);
            Check(state.Count == restored.Count && state.All(p => restored.TryGetValue(p.Key, out var found) && found == p.Value),
                "Manual backup restore changed encoded audio or STBL identities.");
            string Effective(string path) => GameScanner.RadioInfoPathByFile(game, Path.GetFileName(path))!;
            var meta = RadioInfo.Load(Effective(french)).StationByNumber(1)!.GetSampleMeta("AUDIT_KEEP")!.Value;
            Check(meta.DisplayName == "Localized & <title> --" && meta.Artist == "Localized artist",
                $"FH{version} backup replaced localized original metadata with the reference language.");
            foreach (var path in new[] { xml, french })
            {
                var editor = RadioInfo.Load(Effective(path)).StationByNumber(1)!;
                var document = XDocument.Load(Effective(path));
                if (version == 2)
                {
                    var entries = document.Descendants("Entry").Where(e => (string?)e.Attribute("SoundName") == "AUDIT_KEEP").ToArray();
                    Check(entries.Length == 2 && (long?)entries[0].Attribute("DJDrop") != 618 && (long?)entries[1].Attribute("DJDrop") == 618,
                        "Manual restore flattened FH2 playlist markers.");
                }
                else Check(editor.GetMarkers("AUDIT_KEEP")!["StingerStart"] == 6789, "Manual restore recalculated archived StingerStart.");
                Check(PlaylistOrder(path, version).SequenceEqual(PlaylistOrder(Effective(path), version)),
                    $"FH{version} backup changed the saved playlist order in {Path.GetFileName(path)}.");
                Check(string.IsNullOrEmpty(editor.GetSampleMeta("AUDIT_NATIVE")!.Value.Artist),
                    "Backup restore reintroduced the old artist for untagged replacement audio.");
                Check(read.All(t => editor.ReadTracks().Single(r => r.SoundName == t.SoundName).Enabled == t.Enabled),
                    "Backup restore changed inactive tracks.");
            }
            var pendingSources = sources.Select(t => t.SoundName == "AUDIT_KEEP"
                ? t with { DisplayName = "Pending & title" } : t).ToArray();
            var pending = StationBackupService.Create("Azimuth-pending-" + Guid.NewGuid().ToString("N"), game, station, "Tracks", pendingSources);
            try
            {
                await StationBackupService.RestoreAsync(pending, game, new AppSettings { LoudnessNormalize = false });
                Check(new[] { xml, french }.All(path => RadioInfo.Load(Effective(path)).StationByNumber(1)!.GetSampleMeta("AUDIT_KEEP")!.Value.DisplayName == "Pending & title")
                    && RadioInfo.Load(Effective(french)).StationByNumber(1)!.GetSampleMeta("AUDIT_KEEP")!.Value.Artist == "Localized artist",
                    "Restoring staged title changes overwrote an unchanged localized artist.");
            }
            finally { StationBackupService.Delete(pending); }
            CheckBackupCreationFailures(root, game, GameScanner.BankPath(game, station.BankName("Tracks"))!, Effective(french), station, sources);
            File.Copy(bank, bank + ".bak", overwrite: true);
            File.Copy(xml, xml + ".bak", overwrite: true);
            File.Copy(french, french + ".bak", overwrite: true);
            var savedBank = File.ReadAllBytes(bank);
            File.WriteAllText(bank, "damaged bank");
            var originalRestore = BackupService.RestoreStation(game, station);
            Check(originalRestore.Banks == 1 && originalRestore.Langs == 2 && File.ReadAllBytes(bank).SequenceEqual(savedBank),
                "Original station backup restore changed encoded audio.");
            File.WriteAllText(bank, "damaged bank");
            var savedXml = File.ReadAllBytes(xml);
            File.WriteAllBytes(bank + ".bak", savedBank);
            File.WriteAllBytes(xml + ".bak", savedXml);
            File.WriteAllText(xml, "damaged XML");
            var all = BackupService.Restore(game);
            Check(all.Restored == 2 && all.Failed == 0 && File.ReadAllBytes(bank).SequenceEqual(savedBank)
                && File.ReadAllBytes(xml).SequenceEqual(savedXml) && !File.Exists(xml + ".bak"),
                "Full original restore could not recover malformed bank/XML files.");
            await CheckRenamedRestoreAsync(game, bank, xml, french, station, sources, version);
        }
        finally
        {
            if (backup is not null) StationBackupService.Delete(backup);
            File.WriteAllBytes(bank, originalBank);
            File.WriteAllBytes(xml, originalXml);
            foreach (var extra in new[] { french, french + ".bak", bank + ".bak", xml + ".bak" }) File.Delete(extra);
        }
    }

    private static async Task CheckRenamedRestoreAsync(string game, string bank, string xml, string french,
        StationInfo station, BackupTrackSource[] sources, int version)
    {
        var custom = sources.First(track => track.IsCustom);
        var localized = RadioInfo.Load(french);
        var editor = localized.StationByNumber(1)!;
        editor.SetEnabled(custom.SoundName, !custom.Enabled);
        editor.SetMarkers(custom.SoundName, new Dictionary<string, long> { ["TrackStart"] = 4800 }, 48000);
        editor.SetSampleMeta(custom.SoundName, "French title", "French artist");
        localized.Save(french);
        var backup = StationBackupService.Create("Conflicting names", game, station, "Tracks", sources);
        var sibling = Path.Combine(game, version == 2 ? "HZ2_MX_Radio_02_Tracks.bank" : "R2_Tracks.bank");
        try
        {
            var original = BankState(bank);
            File.Copy(bank, sibling);
            UwpBuildChecks.WriteTemplate(bank);
            await StationBackupService.RestoreAsync(backup, game, new AppSettings { LoudnessNormalize = false });
            var effective = GameScanner.BankPath(game, station.BankName("Tracks"))!;
            var restored = FevBank.ReadTrackInfoFromFile(effective);
            var audio = BankState(effective);
            Check(restored.Count == sources.Length && sources.All(track =>
            {
                var id = restored.Single(sample => sample.Index == track.SubIndex).Id;
                return (track.IsCustom ? id != track.BankId : id == track.BankId) && original[track.BankId!.Value] == audio[id];
            }), "Restoring into an empty bank lost a sample, changed its audio or used the wrong ID.");
            var actualId = restored.Single(sample => sample.Index == custom.SubIndex).Id;
            var xmlById = RadioInfo.Load(GameScanner.RadioInfoPathByFile(game, Path.GetFileName(xml))!)
                .StationByNumber(1)!.ReadTracks().ToDictionary(track => Lookup.SoundNameToId(track.SoundName));
            var namesByIndex = restored.ToDictionary(sample => sample.Index, sample => xmlById[sample.Id].SoundName);
            var restoredNames = sources.ToDictionary(track => track.SoundName, track => namesByIndex[track.SubIndex]);
            foreach (var path in new[] { xml, french })
                Check(PlaylistOrder(path, version, restoredNames).SequenceEqual(
                    PlaylistOrder(GameScanner.RadioInfoPathByFile(game, Path.GetFileName(path))!, version)),
                    "Renaming a custom track changed its archived playlist position.");
            var enTrack = xmlById[actualId];
            var frEditor = RadioInfo.Load(GameScanner.RadioInfoPathByFile(game, Path.GetFileName(french))!).StationByNumber(1)!;
            var frTrack = frEditor.ReadTracks().Single(t => t.SoundName == enTrack.SoundName);
            Check(frTrack.Enabled != enTrack.Enabled && enTrack.Enabled == custom.Enabled
                && frEditor.GetMarkers(frTrack.SoundName, 48000)!["TrackStart"] == 4800
                && frTrack.DisplayName == "French title" && frTrack.Artist == "French artist"
                && backup.Manifest.Tracks.Any(t => t.SoundName == custom.SoundName && t.BankId == custom.BankId),
                "Renaming a backup track lost localized playback or metadata, or modified its manifest.");
        }
        finally
        {
            BackupService.Restore(game);
            File.Delete(sibling);
            StationBackupService.Delete(backup);
        }
    }

    private static async Task CheckOverlayBackupAsync(string root, string empty, string encoded, long frames)
    {
        var game = Path.Combine(root, "overlay-backup");
        var media = Directory.CreateDirectory(Path.Combine(game, "media", "Audio")).FullName;
        var pc = Directory.CreateDirectory(Path.Combine(game, "MediaPC", "Audio")).FullName;
        File.WriteAllBytes(Path.Combine(game, "ForzaHorizon6.exe"), []);
        const string extra = "R1_Tracks_CU1";
        var companion = Path.Combine(media, extra + ".bank");
        var addedBank = Path.Combine(pc, extra + ".assets.bank");
        var addedEmpty = Path.Combine(pc, "R1_Tracks_CU2.bank");
        File.Copy(empty, Path.Combine(media, "R1_Tracks.bank"));
        File.Copy(empty, companion);
        File.Copy(encoded, addedBank);
        File.Copy(empty, addedEmpty);
        var english = Path.Combine(media, "RadioInfo_EN.xml");
        var french = Path.Combine(pc, "RadioInfo_FR.xml");
        WriteRadio(english, 3, extra, frames);
        var radio = RadioInfo.Load(english);
        radio.StationByNumber(1)!.SetSampleMeta("AUDIT_NATIVE", "Titre local", null);
        var station = RadioCatalog.Build(game, radio).Single();
        var retired = new XElement(radio.Document.Descendants("RadioStation").Single());
        retired.SetAttributeValue("Number", 2);
        radio.Document.Descendants("RadioStation").Single().AddAfterSelf(retired);
        radio.Save(french);
        var entry = StationBackupService.Create("Overlay roundtrip", game, station, "Tracks", []);
        try
        {
            var saved = entry.Manifest;
            Check(saved.OverlayFiles.Count == 3 && new FileInfo(Path.Combine(entry.Folder, "templates", extra + ".assets.bank")).Length
                < new FileInfo(encoded).Length, "Missing or untrimmed overlay templates.");
            BackupService.Restore(game);
            Check(!File.Exists(french) && !File.Exists(addedBank) && StationBackupService.Matches(saved, game, station),
                "Reset made the manual backup unavailable.");
            var template = Path.Combine(entry.Folder, "templates", extra + ".assets.bank");
            File.Move(template, template + ".saved");
            try
            {
                await StationBackupService.RestoreAsync(entry, game, new AppSettings { LoudnessNormalize = false });
                throw new InvalidOperationException("Restore accepted a missing bank template.");
            }
            catch (FileNotFoundException)
            {
                Check(!File.Exists(french) && !File.Exists(addedBank) && !File.Exists(addedEmpty)
                    && File.ReadAllBytes(companion).SequenceEqual(File.ReadAllBytes(empty)),
                    "An incomplete archive changed game resources.");
            }
            finally { File.Move(template + ".saved", template); }

            var german = Path.Combine(pc, "RadioInfo_DE.xml");
            var newer = RadioInfo.Load(english);
            var germanStation = newer.StationByNumber(1)!;
            germanStation.SetSampleMeta("AUDIT_KEEP", "Lokaler Titel", "Lokaler Artist");
            germanStation.ReconcileTracks(new HashSet<ulong> { Lookup.SoundNameToId("AUDIT_KEEP") }, Lookup.SoundNameToId);
            newer.Save(german);
            var restored = await StationBackupService.RestoreAsync(entry, game, new AppSettings { LoudnessNormalize = false });
            Check(RadioInfo.Load(french).StationByNumber(2) is null, "Recreating a locale revived another archived station.");
            var restoredGerman = RadioInfo.Load(german).StationByNumber(1)!;
            Check(restoredGerman.GetSampleMeta("AUDIT_NATIVE")?.DisplayName == "Original & title"
                && restoredGerman.GetSampleMeta("AUDIT_KEEP") == ("Lokaler Titel", "Lokaler Artist"),
                "Restoring into a new locale lost an archived track or overwrote its local metadata.");
            Check(restored.Banks == 2 && File.Exists(addedEmpty) && File.ReadAllBytes(companion).SequenceEqual(File.ReadAllBytes(empty))
                && FevBank.ReadSkeleton(addedBank).Mode == FevBank.ReadSkeleton(encoded).Mode
                && FevBank.ReadStblIdsFromFile(addedBank).SetEquals(FevBank.ReadStblIdsFromFile(encoded))
                && TrackPack.ExtractSampleFsb(addedBank, 0).SequenceEqual(TrackPack.ExtractSampleFsb(encoded, 0))
                && RadioInfo.Load(french).StationByNumber(1)!.GetSampleMeta("AUDIT_NATIVE")!.Value.DisplayName == "Titre local",
                "Restore did not recreate the overlay banks and French metadata.");
            File.Delete(french);
            saved.OverlayFiles.Remove("RadioInfo_FR.xml");
            await StationBackupService.RestoreAsync(entry, game, new AppSettings { LoudnessNormalize = false });
            Check(RadioInfo.Load(french).StationByNumber(1)!.GetSampleMeta("AUDIT_NATIVE")!.Value.DisplayName == "Titre local",
                "An older XML station snapshot was silently skipped.");
        }
        finally { StationBackupService.Delete(entry); }
    }

    private static async Task CheckBorrowedStationRestoreAsync(string root, string empty, string encoded, long frames)
    {
        var game = Path.Combine(root, "borrowed-restore");
        var media = Directory.CreateDirectory(Path.Combine(game, "media", "Audio")).FullName;
        var pc = Directory.CreateDirectory(Path.Combine(game, "MediaPC", "Audio")).FullName;
        File.WriteAllBytes(Path.Combine(game, "ForzaHorizon6.exe"), []);
        File.Copy(encoded, Path.Combine(media, "R1_Tracks.bank"));
        File.Copy(empty, Path.Combine(media, "R2_Tracks.bank"));
        var overrideBank = Path.Combine(pc, "R1_Tracks.bank");
        File.Copy(empty, overrideBank);
        var english = Path.Combine(media, "RadioInfo_EN.xml");
        WriteRadio(english, 3, "R1_Tracks", frames);
        var original = RadioInfo.Load(english);
        var owner = original.Document.Descendants("RadioStation").Single();
        var neighbor = new XElement(owner);
        neighbor.SetAttributeValue("Number", 2);
        owner.AddAfterSelf(neighbor);
        original.StationByNumber(2)!.RegisterBank("R2_Tracks");
        original.Save(english);
        var stations = RadioCatalog.Build(game, original);
        var installed = RadioInfo.Load(english);
        installed.Document.Descendants("Sample").Remove();
        installed.Document.Descendants("Entry").Remove();
        var overlayXml = Path.Combine(pc, "RadioInfo_EN.xml");
        installed.Save(overlayXml);
        var borrower = stations.Single(s => s.Number == 2);
        var ownBank = Path.Combine(media, "R2_Tracks.bank");
        File.WriteAllText(ownBank, "incomplete bank");
        var before = File.ReadAllBytes(overlayXml);
        try
        {
            BackupService.RestoreStation(game, borrower);
            throw new InvalidOperationException("An unverifiable shared playlist was published.");
        }
        catch (IOException ex) when (ex.Message.Contains(ownBank, StringComparison.OrdinalIgnoreCase))
        {
            Check(File.ReadAllBytes(overlayXml).SequenceEqual(before), "Failed verification changed the live XML.");
        }
        File.Copy(empty, ownBank, overwrite: true);
        BackupService.RestoreStation(game, borrower);
        Check(RadioInfo.Load(overlayXml).StationByNumber(2)!.ReadTracks().Count == 0 && File.Exists(overrideBank),
            "Restoring the borrower reintroduced a track absent from its shared bank.");

        var wav = Path.Combine(root, "longer-shared.wav");
        WriteWave(wav, 4);
        var added = (await BankBuildService.BuildToFileAsync(empty, overrideBank,
            [new BuildItem("AUDIT_NATIVE", true, wav, null, null, null, true)], new AppSettings { LoudnessNormalize = false })).Single();
        var french = Path.Combine(pc, "RadioInfo_FR.xml");
        var localized = RadioInfo.Load(english);
        foreach (var n in new[] { 1, 2 }) localized.StationByNumber(n)!.ApplyReplacement("AUDIT_NATIVE", added.Frames, added.SampleRate);
        localized.Save(french);
        BackupService.RestoreStation(game, stations.Single(s => s.Number == 1));
        var remaining = RadioInfo.Load(french).StationByNumber(2)!.ReadTracks().Single(t => t.SoundName == "AUDIT_NATIVE");
        Check(frames < added.Frames && remaining.SampleLength == frames && !remaining.Replaced
            && remaining.Markers!["End"] < frames, "Overlay-only locale retained timing from a removed shared bank.");
    }

    private static async Task CheckEmptyVariantAndLocalPlaybackAsync(string root, string empty, string encoded, string audio, long frames)
    {
        var game = Path.Combine(root, "backup-local-playback");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, "ForzaHorizon6.exe"), []);
        var en = Path.Combine(game, "RadioInfo_EN.xml");
        var fr = Path.Combine(game, "RadioInfo_FR.xml");
        WriteRadio(en, 3, "R1_Tracks", frames);
        var french = RadioInfo.Load(en);
        var localized = french.StationByNumber(1)!;
        localized.SetEnabled("AUDIT_NATIVE", false);
        localized.SetMarkers("AUDIT_NATIVE", new Dictionary<string, long> { ["TrackStart"] = 8200 }, 48000);
        french.Save(fr);

        var primary = Path.Combine(game, "R1_Tracks.assets.bank");
        var variant = Path.Combine(game, "R1_Tracks_CU2.assets.bank");
        File.Copy(encoded, primary);
        File.Copy(empty, variant);
        var radio = RadioInfo.Load(en);
        var station = RadioCatalog.Build(game, radio).Single();
        var source = BankReader.ReadTracks(primary, radio, 1).Tracks.Select(t => new BackupTrackSource(
            t.SoundName, false, false, false, null, null, t.SubIndex, t.DisplayName, t.Artist, t.SampleLength,
            t.SampleRate, null, t.Enabled, t.Markers?.ToDictionary(), BankId: t.BankId)).ToArray();
        await CheckBuildLockOrderAsync(game, station, primary, en);
        var backup = StationBackupService.Create("Empty-variant regression", game, station, "Tracks", source);
        try
        {
            var custom = Naming.MakeSoundName(133);
            var populated = Path.Combine(root, "backup-populated.bank");
            var settings = new AppSettings { LoudnessNormalize = false };
            var added = (await BankBuildService.BuildToFileAsync(empty, populated,
                [new BuildItem(custom, true, audio, "Later track", null, null, true)], settings)).Single();
            File.Copy(populated, variant, overwrite: true);
            var modified = RadioInfo.Load(en);
            modified.StationByNumber(1)!.RegisterBank("R1_Tracks_CU2");
            modified.StationByNumber(1)!.AddCustom(custom, added.Frames, added.SampleRate, added.DisplayName, null);
            modified.Save(en);

            var de = Path.Combine(game, "RadioInfo_DE.xml");
            File.Copy(fr, de);
            foreach (var locale in new[] { en, fr, de })
            {
                var document = RadioInfo.Load(locale);
                var owner = document.Document.Descendants("RadioStation").Single();
                var neighbor = new XElement(owner);
                neighbor.SetAttributeValue("Number", 2);
                neighbor.Descendants("Sample").Single(sample => (string?)sample.Attribute("SoundName") == "AUDIT_KEEP")
                    .Add(new XElement("BPM", new XAttribute("Value", 117)));
                owner.AddAfterSelf(neighbor);
                var shared = document.StationByNumber(2)!;
                shared.RegisterBank("R1_Tracks_CU2");
                if (shared.GetSampleMeta(custom) is null) shared.AddCustom(custom, added.Frames, added.SampleRate, null, null);
                shared.ApplyReplacement("AUDIT_NATIVE", frames * 2, 48000, preserveMarkers: true);
                shared.SetMarkers("AUDIT_NATIVE", new Dictionary<string, long> { ["TrackStart"] = 1234 }, 48000);
                shared.SetSampleMeta("AUDIT_NATIVE", "Shared title", null);
                shared.SetEnabled("AUDIT_NATIVE", false);
                if (locale == de) owner.Remove();
                document.Save(locale);
            }
            var restored = await StationBackupService.RestoreAsync(backup, game, settings);
            foreach (var file in new[] { "RadioInfo_EN.xml", "RadioInfo_FR.xml", "RadioInfo_DE.xml" })
            {
                var document = RadioInfo.Load(GameScanner.RadioInfoPathByFile(game, file)!);
                var shared = document.StationByNumber(2)!.ReadTracks();
                var sharedNode = document.Document.Descendants("RadioStation").Single(node => (int?)node.Attribute("Number") == 2);
                Check(sharedNode.Descendants("BPM").Any(node => (int?)node.Attribute("Value") == 117),
                    "Manual restore removed the tempo from an unchanged shared track.");
                var track = shared.Single(t => t.SoundName == "AUDIT_NATIVE");
                Check(shared.All(t => t.SoundName != custom) && track.SampleLength == frames && !track.Enabled
                    && track.DisplayName == "Shared title" && track.Markers!["TrackStart"] == 1234,
                    "Manual restore left shared audio stale or overwrote station-specific metadata.");
            }
            Check(restored.Banks == 2 && FevBank.ReadSkeleton(GameScanner.BankPath(game, "R1_Tracks_CU2")!).Stbl.Count == 0
                && RadioInfo.Load(GameScanner.RadioInfoPathByFile(game, "RadioInfo_EN.xml")!).StationByNumber(1)!.ReadTracks().All(t => t.SoundName != custom),
                "Manual restore left audio or XML in a previously empty variant.");
            var saved = RadioInfo.Load(GameScanner.RadioInfoPathByFile(game, "RadioInfo_FR.xml")!).StationByNumber(1)!.ReadTracks().Single(t => t.SoundName == "AUDIT_NATIVE");
            Check(!saved.Enabled && saved.Markers!["TrackStart"] == 8200,
                "Manual restore overrode locale-specific markers or playlist state.");
        }
        finally { StationBackupService.Delete(backup); }
    }

    private static async Task CheckBuildLockOrderAsync(string game, StationInfo station, string bank, string xml)
    {
        var vm = new MainWindowViewModel(new AppSettings { GamePath = game });
        Set(vm, "_selectedStation", station);
        Set(vm, "_selectedLanguage", new LangOption("EN", Path.GetFileName(xml)));
        Set(vm, "_selectedVariant", "Tracks");
        Set(vm, "_otherBanksActive", 20);
        Set(vm, "_loadedBankPath", bank);
        var result = BankReader.ReadTracks(bank, RadioInfo.Load(xml), station.Number);
        foreach (var track in result.Tracks) vm.Tracks.Add(new TrackItemViewModel(track) { Title = "Edited title" });
        Set(vm, "_loadedBankSnapshot", typeof(BankReadResult).GetProperty("Snapshot",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(result)!);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(vm, "_loudnessTask", pending.Task);
        var pc = Directory.CreateDirectory(Path.Combine(game, "mediapc")).FullName;
        var overrideXml = Path.Combine(pc, Path.GetFileName(xml));
        File.Copy(xml, overrideXml);
        using var externalLock = File.OpenRead(overrideXml);
        using var measurement = File.OpenRead(bank);
        var build = vm.BuildAsync();
        try
        {
            Check(vm.IsBuilding && !build.IsCompleted && vm.PendingErrorDialog is null,
                "Build reported its own loudness reader as a file lock before the measurement finished.");
        }
        finally
        {
            measurement.Dispose();
            pending.SetResult();
            await build.WaitAsync(TimeSpan.FromSeconds(10));
        }
        externalLock.Dispose();
        File.Delete(overrideXml);
        Check(!vm.IsBuilding && vm.PendingErrorDialog == FH6RB.Assets.Str.DlgFilesInUseBody,
            "Build ignored an external reader after waiting for the loudness measurement.");
    }

    private static void CheckBackupCreationFailures(string root, string game, string bank, string french,
        StationInfo station, BackupTrackSource[] sources)
    {
        var testRoot = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testRoot);
        var inaccessible = Path.Combine(testRoot, "blocked");
        var backups = Path.Combine(testRoot, "backups");
        File.WriteAllText(inaccessible, "a file occupies the primary backup path");
        var create = typeof(StationBackupService).GetMethod(nameof(StationBackupService.Create),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var log = new List<string>();
        BackupEntry Create(IReadOnlyList<BackupTrackSource> tracks, string destination) => (BackupEntry)create.Invoke(null,
            ["Audit", game, station, "Tracks", tracks, destination, (Action<string>)log.Add, null, null])!;

        var baseBank = Path.Combine(game, Path.GetFileName(bank));
        Check(!string.Equals(baseBank, bank, StringComparison.OrdinalIgnoreCase), "Expected an active MediaPC bank.");
        object Selection(string path)
        {
            var result = BankReader.ReadTracks(path, RadioInfo.Load(french), station.Number);
            var snapshot = typeof(BankReadResult).GetProperty("Snapshot", System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Instance)!.GetValue(result)!;
            var stamp = snapshot.GetType().GetProperty("Stamp")!.GetValue(snapshot)!;
            return Activator.CreateInstance(typeof(ValueTuple<,>).MakeGenericType(typeof(string), stamp.GetType()), path, stamp)!;
        }
        void CheckChangedBank(object selected)
        {
            try
            {
                create.Invoke(null, ["Stale bank", game, station, "Tracks", sources, backups, (Action<string>)log.Add, "EN", selected]);
                throw new InvalidOperationException("A manual editor backup accepted a changed bank.");
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is IOException error
                && error.Message.Contains("since it was opened", StringComparison.Ordinal)) { }
            Check(!Directory.EnumerateFileSystemEntries(backups).Any(), "A rejected backup left a published or partial archive.");
        }
        CheckChangedBank(Selection(baseBank));
        var loaded = Selection(bank);
        var originalTime = File.GetLastWriteTimeUtc(bank);
        try
        {
            File.SetLastWriteTimeUtc(bank, originalTime.AddMinutes(-1));
            CheckChangedBank(loaded);
        }
        finally { File.SetLastWriteTimeUtc(bank, originalTime); }

        CheckFailure(sources, inaccessible, inaccessible);
        Check(Directory.GetFileSystemEntries(testRoot).ToHashSet().SetEquals([inaccessible, backups]),
            "An inaccessible backup folder left unexpected files.");

        var localized = File.ReadAllBytes(french);
        try
        {
            File.WriteAllText(french, "<Radio><RadioStation");
            var entry = Create(sources, backups);
            var second = Create(sources, backups);
            Check(entry.Folder != second.Folder && Path.GetDirectoryName(entry.Folder) == backups,
                "Repeated backups with the same name collided or used the wrong folder.");
            Check(entry.Manifest.Languages.SequenceEqual(["EN"]) && entry.Manifest.TrackCount == sources.Length
                && log.Any(line => line.Contains(french, StringComparison.OrdinalIgnoreCase)),
                "A malformed localization prevented saving or was omitted without a diagnostic.");
            Check(new[] { entry, second }.All(backup => File.Exists(Path.Combine(backup.Folder, "manifest.json"))),
                "The backup manifests were not published.");

            var bad = sources.ToArray();
            bad[^1] = bad[^1] with { SubIndex = sources[0].SubIndex };
            CheckFailure(bad, backups, bank);
            bad[^1] = bad[^1] with { SubIndex = int.MaxValue };
            CheckFailure(bad, backups, bank);
            CheckFailure([], backups, bank);
            var missing = Path.Combine(testRoot, "missing.wav");
            bad[^1] = bad[^1] with { IsReplacing = true, ReplacementPath = missing };
            CheckFailure(bad, backups, missing);
            Check(Directory.GetDirectories(backups).Length == 2, "A failed backup left files or altered existing backups.");
        }
        finally { File.WriteAllBytes(french, localized); }

        void CheckFailure(IReadOnlyList<BackupTrackSource> tracks, string destination, string source)
        {
            try
            {
                Create(tracks, destination);
                throw new InvalidOperationException("A failed backup was reported as complete.");
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is IOException error)
            {
                Check(error.Message.Contains(source, StringComparison.OrdinalIgnoreCase), "A backup failure omitted the file involved.");
            }
        }
    }

    private static IEnumerable<(string? Type, string Name, bool Disabled)> PlaylistOrder(string path, int version,
        IReadOnlyDictionary<string, string>? renamed = null)
    {
        var station = XDocument.Load(path).Descendants("RadioStation").Single(st => (int?)st.Attribute("Number") == 1);
        foreach (var list in station.Elements(version == 2 ? "Playlist" : "PlayList"))
        foreach (var node in list.Nodes())
        {
            var entry = node is XComment comment ? XElement.Parse(comment.Value) : node as XElement;
            var name = (string?)entry?.Attribute(version == 2 ? "SoundName" : "Name");
            if (name is not null) yield return ((string?)list.Attribute("Type"), renamed?.GetValueOrDefault(name, name) ?? name, node is XComment);
        }
    }

    private static void WriteRadio(string path, int version, string bankName, long frames)
    {
        var rate = version == 2 ? 1000 : 48000;
        var length = version == 2 ? (long) Math.Round(frames / 48m, MidpointRounding.AwayFromZero) : frames;
        var sample = new XElement(version == 2 ? "Entry" : "Sample",
            new XAttribute("SoundName", "AUDIT_NATIVE"), new XAttribute("SampleLength", length),
            new XAttribute("DisplayName", "Original & title"), new XAttribute("Artist", "Original artist"),
            new XAttribute("TrackStart", 0), new XAttribute("End", length - 1), new XAttribute("DJDrop", -1),
            new XAttribute("DJStart", 2 * rate), new XAttribute("TrackBreakDown", rate),
            new XAttribute("StingerStart", version == 2 ? rate : 2 * rate - 1000));
        var station = new XElement("RadioStation", new XAttribute("Number", 1), new XAttribute("Name", "Azimuth audit"),
            new XElement("Banks", new XElement("Bank", new XAttribute("Name", bankName))));
        if (version == 2)
        {
            sample.SetAttributeValue("EventName", "/Master/Radio/Track");
            var keep = new XElement(sample);
            keep.SetAttributeValue("SoundName", "AUDIT_KEEP");
            keep.SetAttributeValue("DisplayName", "Keep original");
            keep.SetAttributeValue("Artist", "Keep artist");
            station.Add(new XElement("Playlist", new XAttribute("Type", "FreeroamTracks"), new XElement(sample), new XElement(keep)),
                new XElement("Playlist", new XAttribute("Type", "EventTracks"), new XElement(sample), new XElement(keep)));
        }
        else
        {
            sample.SetAttributeValue("SampleRate", rate);
            var keep = new XElement(sample);
            keep.SetAttributeValue("SoundName", "AUDIT_KEEP");
            keep.SetAttributeValue("DisplayName", "Keep original");
            keep.SetAttributeValue("Artist", "Keep artist");
            station.Add(new XElement("SampleList", new XAttribute("Type", "Track"), sample, keep),
                new XElement("PlayList", new XAttribute("Type", "FreeRoam"), new XElement("Entry", new XAttribute("Name", "AUDIT_NATIVE")), new XElement("Entry", new XAttribute("Name", "AUDIT_KEEP"))),
                new XElement("PlayList", new XAttribute("Type", "Event"), new XElement("Entry", new XAttribute("Name", "AUDIT_NATIVE")), new XElement("Entry", new XAttribute("Name", "AUDIT_KEEP"))));
        }
        new XDocument(new XElement("Radio", new XElement("RadioStations", station))).Save(path);
    }
}
