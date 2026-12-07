using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using FH6RB.Core;
using FH6RB.Services;
using FH6RB.ViewModels;

internal static class RadioBuildChecks
{
    public static async Task RunAsync(string temp, string originalAudio, string replacementAudio, Action<string, int> writeEmptyBank)
    {
        const string bankName = "R1_Tracks";
        const string secondBank = "R1_Tracks_CU1";
        const string stock = "STOCK_TRACK";
        const string english = "RadioInfo_EN.xml";
        const string german = "RadioInfo_DE.xml";
        var installation = Path.Combine(temp, "radio-edits");
        var game = Directory.CreateDirectory(Path.Combine(installation, "mediapc")).FullName;
        var bank = Path.Combine(game, bankName + ".assets.bank");
        var sibling = Path.Combine(game, secondBank + ".assets.bank");
        var settings = new AppSettings { GamePath = installation, LoudnessNormalize = false };
        writeEmptyBank(sibling, 12);
        await BankBuildService.BuildToFileAsync(sibling, bank,
            [new BuildItem(stock, true, originalAudio, null, null, null, true)], settings);

        foreach (var file in new[] { english, german })
        {
            File.WriteAllText(Path.Combine(game, file), $"""
                <Radio><RadioStation Number="1" Name="Test"><Banks><Bank Name="{bankName}"/></Banks>
                  <SampleList Type="Track"><Sample SoundName="{stock}" DisplayName="Stock" Artist="{file}"
                    SampleLength="144000" SampleRate="48000" End="143999" DJDrop="{(file == english ? 123 : 456)}"><BPM Start="0" Value="128"/></Sample></SampleList>
                  <PlayList Type="FreeRoam"><Entry Name="{stock}"/></PlayList>
                </RadioStation></Radio>
                """);
        }

        var media = Directory.CreateDirectory(Path.Combine(installation, "media")).FullName;
        var originals = new[] { bank, Path.Combine(game, english), Path.Combine(game, german) }
            .ToDictionary(path => Path.Combine(media, Path.GetFileName(path)), File.ReadAllBytes);
        foreach (var (path, bytes) in originals) File.WriteAllBytes(path, bytes);
        File.WriteAllBytes(Path.Combine(installation, "ForzaHorizon6.exe"), []);
        var damaged = Path.Combine(game, "RadioInfo_FR.xml");
        File.WriteAllText(damaged, "<Radio");
        var vm = (MainWindowViewModel) RuntimeHelpers.GetUninitializedObject(typeof(MainWindowViewModel));
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(MainWindowViewModel).GetField("<Settings>k__BackingField", fields)!.SetValue(vm, settings);
        var loadedRadio = typeof(MainWindowViewModel).GetField("_loadedRadio", fields)!;
        var build = typeof(MainWindowViewModel).GetMethod("BuildGameFilesAsync", fields)!;
        var scan = GameScanner.Scan(installation);
        Check(scan.IsValid && scan.LanguageFileCount == 2, "A malformed third localization blocked radio edits.");
        var resources = typeof(GameScanner.GameScanResult).GetProperty("Resources", fields)!.GetValue(scan)!;
        var editorResources = typeof(MainWindowViewModel).GetField("_radioResources", fields)!;
        editorResources.SetValue(vm, resources);
        var station = RadioCatalog.Build(installation, Load(english)).Single();
        RadioInfo Load(string file) => RadioInfo.Load(Path.Combine(game, file));
        List<BuildItem> Read(string file) => BankReader.ReadTracks(bank, Load(file), 1).Tracks
            .Select(track => new BuildItem(track.SoundName, false, null, track.DisplayName, track.Artist, null, track.Enabled,
                track.Markers, MarkerSampleRate: track.SampleRate, BankId: track.BankId)).ToList();
        Task<(IReadOnlyList<AddedSample> Added, long Written, int SavedXml, int Dead)> Build(string file, List<BuildItem> items,
            string[]? other = null, string name = bankName, Action<string>? progress = null,
            CancellationToken ct = default, Action? beginCommit = null) =>
            (Task<(IReadOnlyList<AddedSample>, long, int, int)>) build.Invoke(vm,
                [installation, station, name, Path.Combine(game, name + ".assets.bank"), Path.Combine(game, file), other ?? [],
                    resources, items, settings, progress ?? (_ => { }), ct, beginCommit])!;

        var stale = Read(english);
        loadedRadio.SetValue(vm, Load(english));
        var external = Load(english);
        external.Document.Root!.SetAttributeValue("BeforeBuild", "preserved");
        external.Save(Path.Combine(game, english));
        await RejectAsync(() => Build(english, [stale[0] with { Enabled = false }]), "changed on disk");
        loadedRadio.SetValue(vm, null);
        Check(Load(english).StationByNumber(1)!.ReadTracks().Single().Enabled, "A stale edit changed the playlist.");

        var replacement = Read(english)[0] with { IsReplacement = true, SourcePath = replacementAudio };
        var originalBank = File.ReadAllBytes(bank);
        var originalRadio = File.ReadAllBytes(Path.Combine(game, english));
        using (var cancellation = new CancellationTokenSource())
        {
            try
            {
                await Build(english, [replacement], ct: cancellation.Token, beginCommit: cancellation.Cancel);
                throw new InvalidOperationException("The staged radio transaction ignored cancellation.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        Check(File.ReadAllBytes(bank).SequenceEqual(originalBank)
            && File.ReadAllBytes(Path.Combine(game, english)).SequenceEqual(originalRadio)
            && !File.Exists(bank + ".bak") && !File.Exists(Path.Combine(game, ".fhre-transaction.json")),
            "Cancelling before commit changed game files, published a backup, or left a journal.");
        await RejectAsync(() => Build(english, [replacement], progress: _ =>
        {
            var current = Load(english);
            current.Document.Root!.SetAttributeValue("DuringBuild", "preserved");
            current.Save(Path.Combine(game, english));
        }), "changed on disk");
        Check((string?) Load(english).Document.Root!.Attribute("DuringBuild") == "preserved"
            && File.ReadAllBytes(bank).SequenceEqual(originalBank), "A conflicting XML write changed the bank or lost the external edit.");

        var custom = new BuildItem(Naming.MakeSoundName(0), true, replacementAudio, "German title", "Local artist", null, true);
        var competingBank = Path.Combine(temp, "competing.bank");
        await BankBuildService.BuildToFileAsync(sibling, competingBank, [custom], settings);
        var emptySibling = File.ReadAllBytes(sibling);
        var xmlBeforeConflict = File.ReadAllBytes(Path.Combine(game, german));
        await RejectAsync(() => Build(german, [..Read(german), custom],
            beginCommit: () => File.Copy(competingBank, sibling, overwrite: true)), "already in use");
        Check(File.ReadAllBytes(bank).SequenceEqual(originalBank)
            && File.ReadAllBytes(Path.Combine(game, german)).SequenceEqual(xmlBeforeConflict)
            && File.ReadAllBytes(sibling).SequenceEqual(File.ReadAllBytes(competingBank)),
            "A late import ID conflict modified the station or reverted an external bank update.");
        File.WriteAllBytes(sibling, emptySibling);
        await Build(german, [..Read(german), custom]);
        resources = resources.GetType().GetMethod("RefreshAfterBuild", fields)!.Invoke(resources, [installation])!;
        editorResources.SetValue(vm, resources);
        await Build(english, Read(english), [german]);
        Check(Load(german).StationByNumber(1)!.GetSampleMeta(custom.SoundName)?.DisplayName == custom.DisplayName,
            "A reference locale without a sample deleted the other locale's metadata.");

        var enabled = Read(english).Select(item => item.SoundName == custom.SoundName ? item with { Enabled = true } : item).ToList();
        await Build(english, enabled);
        Check(Read(english).Single(item => item.SoundName == custom.SoundName) is { Enabled: true, Artist: "Local artist" },
            "Enabling audio from another language failed to create its local XML entry.");
        var unused = vm.CreateCustomStub(Path.Combine(temp, "absent.wav")).SoundName;
        Check(unused != custom.SoundName, "The allocator reused an occupied ID.");
        await RejectAsync(() => Build(english, [custom], name: secondBank), "already in use");

        var rename = Read(english).Select(item => item.SoundName == stock ? item with { DisplayName = "New title" } : item).ToList();
        await Build(english, rename, [german]);
        Check(Load(german).StationByNumber(1)!.GetSampleMeta(stock) == ("New title", german),
            "A title-only edit overwrote another language's artist.");

        foreach (var file in new[] { english, german })
        {
            var radioWithMarkers = Load(file);
            var editor = radioWithMarkers.StationByNumber(1)!;
            if (file == german) editor.SetSampleMeta(custom.SoundName, "Localized title", "Localized artist");
            foreach (var name in new[] { stock, custom.SoundName })
                editor.SetMarkers(name, new Dictionary<string, long> { ["DJDrop"] = file == english ? 12000 : 24000 }, 48000);
            radioWithMarkers.Save(Path.Combine(game, file));
        }
        List<TrackItemViewModel> ReadForReplacement() => BankReader.ReadTracks(bank, Load(english), 1).Tracks
            .Select(track => new TrackItemViewModel(track)).ToList();
        var partial = ReadForReplacement();
        var stockTrack = partial.Single(track => track.SoundName == stock);
        var draft = new EditWindowViewModel(stockTrack);
        draft.AllMarkers.Single(marker => marker.Name == "TrackStart").Position = 371;
        draft.Apply(stockTrack);
        await Build(english, partial.Select(track => track.CreateBuildItem()).ToList(), [german]);
        var localizedMarkers = Load(german).StationByNumber(1)!.GetMarkers(stock)!;
        Check(localizedMarkers["TrackStart"] == 371 && localizedMarkers["DJDrop"] == 24000,
            "A stock marker edit overwrote another locale's untouched position.");
        var preserveTags = ReadForReplacement().Select(track =>
        {
            track.StageReplacement(replacementAudio, "Unused", null, 1, resetMarkers: false, replaceMetadata: false);
            return track.CreateBuildItem();
        }).ToList();
        await Build(english, preserveTags, [german]);
        var germanEditor = Load(german).StationByNumber(1)!;
        Check(germanEditor.GetSampleMeta(stock) == ("New title", german)
            && germanEditor.GetSampleMeta(custom.SoundName) == ("Localized title", "Localized artist"),
            "Keeping tags during replacement overwrote localized metadata.");
        foreach (var name in new[] { stock, custom.SoundName })
            Check(Load(english).StationByNumber(1)!.GetMarkers(name, 48000)!["DJDrop"] == 12000
                && germanEditor.GetMarkers(name, 48000)!["DJDrop"] == 24000,
                "Replacing audio with markers unchecked overwrote a locale's own marker.");

        var replaceCustomTags = ReadForReplacement().Select(track =>
        {
            if (track.IsCustom)
                track.StageReplacement(replacementAudio, "Replacement title", null, 1, resetMarkers: false);
            return track.CreateBuildItem();
        }).ToList();
        await Build(english, replaceCustomTags, [german]);
        Check(new[] { english, german }.All(file =>
            Load(file).StationByNumber(1)!.GetSampleMeta(custom.SoundName) == ("Replacement title", null)),
            "Replacing custom track tags kept the old artist for untagged audio.");

        var repeated = ReadForReplacement();
        foreach (var track in repeated)
        {
            track.StageReplacement(originalAudio, "First title", null, 3, resetMarkers: false);
            track.StageReplacement(replacementAudio, "Unused", "Unused", 1, resetMarkers: false, replaceMetadata: false);
            var edit = new EditWindowViewModel(track);
            edit.AllMarkers.Single(m => m.Name == "TrackStart").Position = 4800;
            edit.Apply(track);
        }
        await Build(english, repeated.Select(track => track.CreateBuildItem()).ToList(), [german]);
        foreach (var file in new[] { english, german })
        {
            var editor = Load(file).StationByNumber(1)!;
            foreach (var track in repeated)
            {
                var markers = editor.GetMarkers(track.SoundName, 48000)!;
                Check(editor.GetSampleMeta(track.SoundName) == ("First title", null),
                    "A second replacement with tags unchecked lost the first replacement's metadata.");
                Check(markers["TrackStart"] == 4800 && markers["DJDrop"] == (file == english ? 12000 : 24000),
                    "Applying a manual marker edit overwrote an untouched localized marker.");
            }
        }

        await Build(english, Read(english).Select(item => item.SoundName == stock ? replacement : item).ToList());
        await Build(english, Read(english).Select(item => item.SoundName == stock ? stale[0] with { RestoreFromBak = true } : item).ToList());
        foreach (var file in new[] { english, german })
        {
            var row = Load(file).Document.Descendants("Sample").Single(sample => (string?) sample.Attribute("SoundName") == stock);
            Check((long?)row.Attribute("DJDrop") == (file == english ? 123 : 456),
                "Restore default did not read the individual language's original markers.");
            Check((string?) row.Element("BPM")?.Attribute("Value") == "128" && row.Attribute("Replaced") is null,
                "Restoring a track lost its original BPM or kept its replacement flag.");
        }

        var radio = Load(english);
        var note = $"Migration note containing Name=\"{custom.SoundName}\"";
        radio.Document.Descendants("PlayList").Single().Add(new XComment(note));
        radio.Save(Path.Combine(game, english));
        await Build(english, Read(english).Where(item => item.SoundName != custom.SoundName).ToList());
        Check(Load(english).Document.DescendantNodes().OfType<XComment>().Any(comment => comment.Value == note),
            "Deleting a track removed an unrelated playlist comment.");

        const string siblingTrack = "SIBLING_TRACK";
        foreach (var file in new[] { english, german })
        {
            var document = Load(file);
            var node = document.Document.Descendants("RadioStation").Single();
            if (file == english) node.Element("Banks")!.Add(new XElement("Bank", new XAttribute("Name", secondBank)));
            node.Element("SampleList")!.Add(new XElement("Sample", new XAttribute("SoundName", siblingTrack)));
            node.Element("PlayList")!.Add(new XElement("Entry", new XAttribute("Name", siblingTrack)));
            document.Save(Path.Combine(game, file));
        }
        File.WriteAllBytes(sibling, []);
        scan = GameScanner.Scan(installation);
        Check(scan.IsValid && scan.BankCount == 1 && scan.ResourceFailures.Count == 2,
            "The partial scan did not isolate the damaged bank and XML.");
        resources = typeof(GameScanner.GameScanResult).GetProperty("Resources", fields)!.GetValue(scan)!;
        editorResources.SetValue(vm, resources);

        await Build(english, Read(english).Select(item => item.SoundName == stock ? replacement : item).ToList(), [german]);
        resources = resources.GetType().GetMethod("RefreshAfterBuild", fields)!.Invoke(resources, [installation])!;
        editorResources.SetValue(vm, resources);
        await Build(english, Read(english).Select(item => item with { DisplayName = "Edited with damaged sibling" }).ToList(), [german]);
        foreach (var file in new[] { english, german })
        {
            var siblingEntry = Load(file).StationByNumber(1)!.ReadTracks().Single(track => track.SoundName == siblingTrack);
            Check(siblingEntry.Enabled, "Building removed playlist metadata belonging to a skipped bank.");
        }
        Check(new FileInfo(sibling).Length == 0 && File.ReadAllText(damaged) == "<Radio",
            "Building rewrote a skipped file.");
        var fresh = custom with { SoundName = Naming.MakeSoundName(99) };
        await RejectAsync(() => Build(english, [..Read(english), fresh]), "could not verify track IDs");

        var extra = Path.Combine(game, "R1_Tracks_CU2.assets.bank");
        var template = new FevBank(originalBank);
        File.WriteAllBytes(extra, template.WithStblAndFsb(FevBank.BuildStbl([(Lookup.SoundNameToId(siblingTrack), 0)]),
            template.ExtractFsb5()));
        var countOther = typeof(MainWindowViewModel).GetMethod("CountOtherActiveTracks", BindingFlags.Static | BindingFlags.NonPublic)!;
        var countRadio = Load(english);
        var selected = BankReader.ReadTracks(bank, countRadio, 1);
        int OtherCount(GameScanner.GameScanResult result) => (int)countOther.Invoke(null,
            [result.GetType().GetProperty("Resources", fields)!.GetValue(result), countRadio.StationByNumber(1), bankName, selected])!;
        Check(OtherCount(scan) == 0 && OtherCount(GameScanner.Scan(installation)) == 1,
            "The playlist minimum did not distinguish available audio from entries in a skipped bank.");
        File.Delete(extra);

        var brokenAudio = File.ReadAllBytes(competingBank);
        var fsbOffset = brokenAudio.AsSpan().IndexOf("FSB5"u8);
        Check(fsbOffset >= 0, "The test bank has no embedded audio.");
        brokenAudio[fsbOffset] = 0;
        File.WriteAllBytes(sibling, brokenAudio);
        await Build(english, [..Read(english), fresh], [german]);
        Check(Read(english).Any(item => item.SoundName == fresh.SoundName) && File.ReadAllBytes(sibling).SequenceEqual(brokenAudio),
            "The editor did not add a track when the skipped bank still had a verifiable track table.");

        var withoutFresh = Read(english).Where(item => item.SoundName != fresh.SoundName).ToList();
        File.WriteAllBytes(sibling, []);
        var beforeDelete = File.ReadAllBytes(bank);
        await RejectAsync(() => Build(english, withoutFresh, [german]), "could not verify track IDs");
        Check(File.ReadAllBytes(bank).SequenceEqual(beforeDelete) && Load(english).StationByNumber(1)!.GetSampleMeta(fresh.SoundName) is not null,
            "An unverifiable deletion changed the bank or XML.");
        File.WriteAllBytes(sibling, brokenAudio);
        await Build(english, withoutFresh, [german]);
        foreach (var file in new[] { english, german })
        {
            var document = Load(file);
            Check(!document.Document.Descendants().Attributes().Any(attribute => attribute.Value == fresh.SoundName)
                && document.StationByNumber(1)!.ReadTracks().Any(track => track.SoundName == siblingTrack && track.Enabled),
                "Deleting a verified track left playlist references or removed unrelated metadata.");
        }

        File.WriteAllBytes(sibling, emptySibling);
        File.WriteAllText(damaged, """<Radio><RadioStation Number="1"/></Radio>""");
        scan = GameScanner.Scan(installation);
        Check(scan.IsValid && scan.LanguageFileCount == 3 && scan.BankCount == 2 && scan.ResourceFailures.Count == 0,
            "A rescan did not restore the repaired resources.");
        Check(originals.All(file => File.ReadAllBytes(file.Key).SequenceEqual(file.Value) && !File.Exists(file.Key + ".bak")),
            "Building MediaPC changed files in Media.");
        Console.WriteLine("Verified RadioInfo conflicts, cross-language custom tracks, ID reservations, localized metadata and BPM restoration.");
    }

    private static async Task RejectAsync(Func<Task> action, string message)
    {
        try
        {
            await action();
        }
        catch (IOException ex) when (ex.Message.Contains(message, StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException($"Expected the build to be rejected with '{message}'.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
