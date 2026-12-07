using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FH6RB.Assets;
using FH6RB.Core;
using FH6RB.Services;
using FH6RB.ViewModels;
using static TestSupport;

internal static class AccessChecks
{
    public static void Run(string root)
    {
        CheckGameFileTransaction(root);
        CheckMediaFolders(root);
        CheckPartialRestore(root);
        CheckAvailableStations(root);
        CheckRadioScanWarning();
        foreach (var obfuscated in new[] { false, true })
        {
            var game = Path.Combine(root, obfuscated ? "access-obfuscated" : "access-normal");
            Directory.CreateDirectory(game);
            File.WriteAllBytes(Path.Combine(game, "forza_x64_release_final.exe"), []);
            File.WriteAllText(Path.Combine(game, "AppxManifest.xml"), SyntheticChecks.Manifest);
            var audio = Path.Combine(game, obfuscated ? "gq6$l" : "media", obfuscated ? "l=6$h" : "audio");
            var banks = Path.Combine(audio, obfuscated ? "vgh6hu=~" : "fmodopus", obfuscated ? "]j(" : "x64");
            Directory.CreateDirectory(banks);
            string Physical(string name) => obfuscated ? Fh3FileNameCodec.Encode(name) : name;
            var english = Path.Combine(audio, Physical("RadioInfo_EN.xml"));
            var french = Path.Combine(audio, Physical("RadioInfo_FR.xml"));
            var german = Path.Combine(audio, Physical("RadioInfo_DE.xml"));
            var bank = Path.Combine(banks, Physical("R1_Tracks.bank"));
            var dlc = Path.Combine(banks, Physical("R1_Tracks_PDLC1.bank"));
            File.WriteAllText(english, SyntheticChecks.Xml());
            File.WriteAllText(french, SyntheticChecks.Xml());
            File.WriteAllText(german, SyntheticChecks.Xml());
            UwpBuildChecks.WriteTemplate(bank);
            UwpBuildChecks.WriteTemplate(dlc);
            File.WriteAllBytes(Path.Combine(banks, Physical("R1_LFE.bank")), []);
            var archive = Directory.CreateDirectory(Path.Combine(game, "ZZ-archive")).FullName;
            var archivedBank = Path.Combine(archive, "R1_Tracks.assets.bank");
            var archivedXml = Path.Combine(archive, "RadioInfo_EN.xml");
            File.WriteAllBytes(archivedBank, []);
            File.WriteAllBytes(archivedXml, []);
            var resources = new[] { english, french, german, bank, dlc };
            var contents = resources.ToDictionary(p => p, File.ReadAllBytes);
            using (var lockedArchive = new FileStream(archivedBank, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                CheckReadable(GameScanner.Scan(game));
                Check(GameScanner.BankPath(game, "R1_Tracks") == bank
                    && GameScanner.RadioInfoPathByFile(game, "RadioInfo_EN.xml") == english,
                    "Public path resolution chose an archived bank or XML.");
            }
            File.Delete(bank);
            Check(GameScanner.BankPath(game, "R1_Tracks") is null,
                "An archived copy replaced a missing bank in the active audio tree.");
            File.WriteAllBytes(bank, contents[bank]);
            CheckReadable(GameScanner.Scan(game));
            CheckReadable(ScanResources(game));

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var all = ScanResources(game, path =>
            {
                visited.Add(Path.GetFullPath(path));
                ReadOne(path);
            });
            CheckReadable(all);
            Check(visited.SetEquals(resources.Select(Path.GetFullPath)), "The scanner did not probe exactly the selected resources.");

            foreach (var target in new[] { french, dlc })
            {
                var denied = ScanResources(game, path =>
                {
                    if (SamePath(path, target)) throw new UnauthorizedAccessException("Synthetic resource read denial.");
                    ReadOne(path);
                });
                CheckFailure(denied, GameScanner.GameScanIssue.ResourceReadDenied, target);

                var readError = ScanResources(game, path =>
                {
                    if (SamePath(path, target)) throw new IOException("Synthetic CRC read failure.", unchecked((int) 0x80070017));
                    ReadOne(path);
                });
                CheckFailure(readError, GameScanner.GameScanIssue.ResourceReadError, target);

                foreach (var hresult in new[] { unchecked((int) 0x80070020), unchecked((int) 0x80070021) })
                {
                    var sharing = ScanResources(game, path =>
                    {
                        if (SamePath(path, target)) throw new IOException("Synthetic sharing violation.", hresult);
                        ReadOne(path);
                    });
                    CheckFailure(sharing, GameScanner.GameScanIssue.TransientLock, target);
                }
            }

            foreach (var target in new[] { english, bank })
            {
                using (var exclusive = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Check(Directory.GetFiles(Path.GetDirectoryName(target)!).Contains(target), "A file sharing lock unexpectedly prevented directory enumeration.");
                    CheckFailure(GameScanner.Scan(game), GameScanner.GameScanIssue.TransientLock, target);
                    CheckFailure(ScanResources(game), GameScanner.GameScanIssue.TransientLock, target);
                }
                CheckReadable(ScanResources(game));
            }

            using (var xmlReader = new FileStream(english, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var bankReader = new FileStream(bank, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ReadOne(english);
                ReadOne(bank);
                CheckReadable(ScanResources(game));
            }
            Check(resources.All(p => File.ReadAllBytes(p).AsSpan().SequenceEqual(contents[p])), "A resource-read capability scan changed fixture content.");
            File.WriteAllBytes(bank, contents[bank][..25]);
            CheckSkippedBank(GameScanner.Scan(game), game, bank);
            Check(BankReader.ReadTracks(bank, RadioInfo.Load(english), 1).Error is not null,
                "A truncated bank was loaded as an empty station.");
            File.WriteAllBytes(bank, contents[bank]);
            CheckEmbeddedBankValidation(game, bank, contents[bank]);
            CheckResourceFailureReport(game, bank, dlc, german);
            CheckMalformedLanguages(game, english, french, german);
            CheckMainWindowResourceError(game);
            CheckSettingsScanDetails(game);
        }
        CheckSettingsPersistence(root);
        Console.WriteLine("Verified active resource selection, read diagnostics, bank and XML validation, shared reads and lock recovery.");
    }

    private static void CheckAvailableStations(string root)
    {
        var game = Directory.CreateDirectory(Path.Combine(root, "available-stations")).FullName;
        File.WriteAllBytes(Path.Combine(game, "ForzaHorizon5.exe"), []);
        var main = Path.Combine(game, "R1_Tracks.bank");
        var variant = Path.Combine(game, "R1_Tracks_PDLC1.bank");
        var other = Path.Combine(game, "R2_Tracks.bank");
        var unrelated = Path.Combine(game, "R3_Tracks.bank");
        foreach (var path in new[] { main, variant, other, unrelated }) UwpBuildChecks.WriteTemplate(path);
        File.WriteAllText(Path.Combine(game, "RadioInfo_EN.xml"), """<Radio><RadioStation Number="1"/><RadioStation Number="2"/></Radio>""");
        File.WriteAllText(Path.Combine(game, "RadioInfo_FR.xml"), """<Radio><RadioStation Number="1"/></Radio>""");
        File.WriteAllText(Path.Combine(game, "RadioInfo_DE.xml"), """<Radio><RadioStation Number="2"/></Radio>""");
        var vm = CreateVm(game, "RadioInfo_EN.xml");
        try
        {
            vm.Settings.LastLanguage = "RadioInfo_EN.xml";
            vm.Settings.LastStationBank = "R1_Tracks_";
            Method("ApplyGameScan").Invoke(vm, [GameScanner.Scan(game)]);
            Check(vm.SelectedVariant == "Tracks" && vm.Variants.Count == 2, "Fixture lost the base bank or DLC variant.");

            File.WriteAllBytes(main, []);
            var scan = GameScanner.Scan(game);
            Method("ApplyGameScan").Invoke(vm, [scan]);
            Check(scan.IsValid && vm.HasRadioScanWarning && scan.BankCount == 3 && vm.SelectedStation?.Number == 1
                && vm.Variants.SequenceEqual(["PDLC1"]) && vm.SelectedVariant == "PDLC1",
                "The editor did not fall back to a usable variant of the same station.");
            vm.SelectedLanguage = vm.Languages.Single(l => l.FileName == "RadioInfo_FR.xml");
            Method("RebuildStations").Invoke(vm, [null]);
            Check(vm.Stations.Count == 1 && vm.Variants.SequenceEqual(["PDLC1"]),
                "Changing language reintroduced a damaged variant.");

            File.WriteAllBytes(variant, []);
            vm.Settings.LastLanguage = "RadioInfo_FR.xml";
            scan = GameScanner.Scan(game);
            Method("ApplyGameScan").Invoke(vm, [scan]);
            Check(scan.IsValid && scan.LanguageFileCount == 2 && vm.SelectedStation?.Number == 2
                && vm.SelectedLanguage?.FileName == "RadioInfo_EN.xml"
                && vm.Languages.All(l => l.FileName != "RadioInfo_FR.xml") && scan.ResourceFailures.Count == 2,
                "The editor did not fall back to a supported language and station after losing all variants.");

            File.WriteAllBytes(other, []);
            scan = GameScanner.Scan(game);
            Check(!scan.IsValid && scan.Issue == GameScanner.GameScanIssue.InvalidRadioResource
                && scan.ResourceFailures.Count == 3 && scan.ResourceFailures.All(failure => failure.Kind == GameScanner.RadioResourceKind.Bank),
                "A healthy bank without a matching station hid the relevant bank failures.");

            UwpBuildChecks.WriteTemplate(main);
            var repaired = GameScanner.Scan(game);
            var hasChanges = Method("HasGameResourceChanges");
            Check((bool)hasChanges.Invoke(vm, [repaired])!, "A rescan of the same folder ignored a repaired bank.");
            Method("ApplyGameScan").Invoke(vm, [repaired]);
            Check(vm.SelectedStation?.Number == 1 && vm.SelectedVariant == "Tracks"
                && vm.Languages.Any(language => language.FileName == "RadioInfo_FR.xml")
                && !(bool)hasChanges.Invoke(vm, [repaired])!, "The catalog did not adopt the repaired resources.");
            UwpBuildChecks.WriteTemplate(variant);
            UwpBuildChecks.WriteTemplate(other);
            Method("ApplyGameScan").Invoke(vm, [GameScanner.Scan(game)]);
            Check(!vm.HasRadioScanWarning, "Repairing the last damaged bank left the warning button visible.");
        }
        finally { ReleaseVm(vm); }
    }

    private static void CheckRadioScanWarning()
    {
        var vm = (MainWindowViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainWindowViewModel));
        var report = typeof(MainWindowViewModel).GetProperty("RadioScanWarning", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var visibilityChanges = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.HasRadioScanWarning)) visibilityChanges++; };
        string? Warning(GameScanner.GameScanResult scan)
        {
            Method("UpdateRadioScanWarning").Invoke(vm, [scan]);
            var text = (string?)report.GetValue(vm);
            Check(vm.HasRadioScanWarning == (text is not null), "Warning button visibility and its report disagree.");
            return text;
        }
        var clean = new GameScanner.GameScanResult(true, GameScanner.GameScanIssue.None, null, "ForzaHorizon5.exe", 2, 1);
        Check(Warning(clean) is null && Warning(clean with { IsValid = false, ExePath = null }) is null,
            "A clean scan or a scan without an installation displayed a warning.");

        var xmlPath = Path.Combine("media", "RadioInfo_DE.xml");
        var bankPath = Path.Combine("mediapc", "R2_Tracks.bank");
        var partial = clean with
        {
            ResourceFailures = [
                new(GameScanner.RadioResourceKind.Xml, "RadioInfo_DE.xml", xmlPath, GameScanner.GameScanIssue.InvalidRadioResource,
                    "Unexpected end of file.") { Location = "Line 4, position 2." },
                new(GameScanner.RadioResourceKind.Bank, "R2_Tracks.bank", bankPath, GameScanner.GameScanIssue.InvalidRadioResource,
                    "Invalid track table.")]
        };
        var warning = Warning(partial);
        Check(warning?.Split(Environment.NewLine).SequenceEqual(
            [Str.DlgRadioScanPartial, "", $"File: {xmlPath}", "Reason: Unexpected end of file.", "Line 4, position 2.",
             "", $"File: {bankPath}", "Reason: Invalid track table."]) == true,
            "The warning did not separate files, reasons and optional XML locations.");

        var blocked = partial with { IsValid = false, Issue = GameScanner.GameScanIssue.NoMatchingStations };
        warning = Warning(blocked);
        Check(warning?.StartsWith(Str.DlgRadioScanBlocked + Environment.NewLine + Str.ErrScanNoMatchingStations, StringComparison.Ordinal) == true
            && warning.Contains(bankPath), "A blocked scan lost its outcome or file list.");
        Check(Warning(blocked with { ResourceFailures = [] }) == Str.ErrScanNoMatchingStations,
            "A recognized installation without matching stations lost its blocking reason.");
        Check(Warning(clean with { Issue = GameScanner.GameScanIssue.PartialAccess, Detail = "locked folder" })?.Contains("locked folder") == true,
            "A partially accessible installation lost its warning.");
        Check(Warning(clean) is null && visibilityChanges == 2, "The warning button did not appear and disappear on rescan.");
    }

    private static void CheckEmbeddedBankValidation(string game, string bank, byte[] templateBytes)
    {
        var template = new FevBank(templateBytes);
        var fsb = new byte[60 + 16 + 64];
        "FSB5"u8.CopyTo(fsb);
        BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(12), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(20), 64);
        BinaryPrimitives.WriteUInt64LittleEndian(fsb.AsSpan(60), 64UL << 34);
        BinaryPrimitives.WriteUInt64LittleEndian(fsb.AsSpan(68), (64UL << 34) | (1UL << 7));
        var stbl = FevBank.BuildStbl([(1UL, 0), (2UL, 1)]);
        try
        {
            File.WriteAllBytes(bank, template.FillEmpty(stbl, fsb));
            CheckReadable(GameScanner.Scan(game));

            var missingReference = File.ReadAllBytes(bank);
            var sndh = missingReference.AsSpan().IndexOf("SNDH"u8);
            missingReference.AsSpan(sndh + 12, 8).Clear();
            File.WriteAllBytes(bank, missingReference);
            var missingScan = GameScanner.Scan(game);
            CheckSkippedBank(missingScan, game, bank);
            Check(missingScan.ResourceFailures.Single().Reason.Contains("SNDH")
                && BankReader.ReadTracks(bank, null, 1).Error is not null,
                "An embedded FSB5 with a missing reference was loaded as streamed audio.");

            void CheckRejected(byte[] entries, byte[] audio, string reason)
            {
                File.WriteAllBytes(bank, template.FillEmpty(entries, audio));
                var scan = GameScanner.Scan(game);
                CheckSkippedBank(scan, game, bank);
                Check(scan.ResourceFailures.Single().Reason.Contains(reason, StringComparison.Ordinal),
                    $"The scan omitted the reason for invalid embedded audio: {reason}");
            }

            CheckRejected(FevBank.BuildStbl([(1UL, 0), (2UL, 2)]), fsb, "outside the FSB5 sample table");
            CheckRejected(FevBank.BuildStbl([(1UL, 0), (2UL, 0)]), fsb, "Duplicate STBL sample index");
            var brokenHeader = (byte[])fsb.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(brokenHeader.AsSpan(8), 3);
            CheckRejected(stbl, brokenHeader, "FSB5 sample header region is invalid");
            CheckRejected(stbl, fsb[..^1], "FSB5 header or data region lies outside the bank");
        }
        finally
        {
            File.WriteAllBytes(bank, templateBytes);
        }
    }

    private static void CheckResourceFailureReport(string game, string bank, string dlc, string german)
    {
        var originals = new[] { bank, dlc, german }.ToDictionary(path => path, File.ReadAllBytes);
        try
        {
            File.WriteAllBytes(bank, []);
            File.WriteAllBytes(dlc, originals[dlc][..25]);
            File.WriteAllText(german, "<Radio>\n<RadioStation>\n</Radio>");
            var scan = GameScanner.Scan(game);
            Check(!scan.IsValid && scan.Issue == GameScanner.GameScanIssue.InvalidRadioResource
                && scan.ResourceFailures.Count == 3, "The scanner did not report all damaged radio files.");
            var xmlFailure = scan.ResourceFailures.Single(failure => failure.Kind == GameScanner.RadioResourceKind.Xml);
            var location = new System.Xml.XmlException(string.Empty, null, 3, 3).Message.Trim();
            Check(xmlFailure.Location == location && !xmlFailure.Reason.Contains(location, StringComparison.Ordinal)
                && scan.ResourceFailures.Where(failure => failure.Kind == GameScanner.RadioResourceKind.Bank).All(failure => failure.Location is null),
                "The scanner lost the XML error location, duplicated it in the reason, or assigned a location to a bank.");
            var settings = new AppSettings();
            var picker = new SettingsWindowViewModel(settings);
            var select = typeof(SettingsWindowViewModel).GetMethod("SelectGamePathAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            ((Task)select.Invoke(picker, [game])!).GetAwaiter().GetResult();
            var lastScan = (GameScanner.GameScanResult?)typeof(SettingsWindowViewModel)
                .GetProperty("LastScan", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(picker);
            Check(lastScan?.ResourceFailures.SequenceEqual(scan.ResourceFailures) == true
                && !picker.IsValid && !picker.Saved && settings.GamePath != game,
                "Selecting a blocked installation lost its warning details or saved the invalid path.");
            foreach (var path in originals.Keys)
            {
                var name = GameScanner.LogicalFileName(path);
                var entry = scan.ResourceFailures.Single(failure => failure.FileName == name);
                var kind = path == german ? GameScanner.RadioResourceKind.Xml : GameScanner.RadioResourceKind.Bank;
                Check(entry.Kind == kind && entry.RelativePath == Path.GetRelativePath(game, path)
                    && entry.Issue == GameScanner.GameScanIssue.InvalidRadioResource && !string.IsNullOrWhiteSpace(entry.Reason),
                    $"The failure report lost details for {name}.");
            }

            var access = ScanResources(game, path =>
            {
                if (SamePath(path, bank)) throw new IOException("Sharing violation.", unchecked((int)0x80070020));
                if (SamePath(path, dlc)) throw new IOException("CRC read failure.", unchecked((int)0x80070017));
                if (SamePath(path, german)) throw new UnauthorizedAccessException("Access denied.");
                ReadOne(path);
            });
            Check(access.ResourceFailures.Count == 3 && access.ResourceFailures.Select(failure => failure.Issue).ToHashSet()
                .SetEquals([GameScanner.GameScanIssue.TransientLock, GameScanner.GameScanIssue.ResourceReadError,
                    GameScanner.GameScanIssue.ResourceReadDenied])
                && access.ResourceFailures.Any(failure => failure.Reason == "CRC read failure."),
                "The scanner did not distinguish file access failures in a mixed scan.");
        }
        finally
        {
            foreach (var (path, bytes) in originals) File.WriteAllBytes(path, bytes);
        }
    }

    private static void CheckMalformedLanguages(string game, string english, string french, string german)
    {
        var files = new[] { english, french, german }.ToDictionary(path => path, File.ReadAllBytes);
        var vm = CreateVm(game, "RadioInfo_EN.xml");
        try
        {
            File.WriteAllText(german, "<Radio><RadioStation");
            vm.Settings.LastLanguage = "RadioInfo_DE.xml";
            var scan = GameScanner.Scan(game);
            Method("ApplyGameScan").Invoke(vm, [scan]);
            Check(scan.IsValid && scan.LanguageFileCount == 2 && vm.SelectedLanguage?.FileName == "RadioInfo_EN.xml"
                && vm.Languages.All(l => l.FileName != "RadioInfo_DE.xml") && vm.Stations.Count > 0
                && scan.SkippedLanguages.SequenceEqual(["RadioInfo_DE.xml"]) && !vm.HasResourceError
                && scan.ResourceFailures.Single().FileName == "RadioInfo_DE.xml",
                "A malformed preferred localization blocked or broadened the editor selection.");
            File.WriteAllBytes(english, []);
            scan = GameScanner.Scan(game);
            Method("ApplyGameScan").Invoke(vm, [scan]);
            Check(scan.IsValid && vm.Languages.Single().FileName == "RadioInfo_FR.xml"
                && scan.SkippedLanguages.ToHashSet().SetEquals(["RadioInfo_EN.xml", "RadioInfo_DE.xml"]),
                "A single usable localization did not remain available.");
            File.WriteAllText(french, "<Radio/>");
            scan = GameScanner.Scan(game);
            Check(!scan.IsValid && scan.Issue == GameScanner.GameScanIssue.NoMatchingStations
                && scan.ResourceFailures.All(failure => failure.FileName != "RadioInfo_FR.xml"),
                "A readable XML without matching stations was classified as damaged.");
            File.WriteAllBytes(french, []);
            scan = GameScanner.Scan(game);
            Check(!scan.IsValid && scan.Issue == GameScanner.GameScanIssue.InvalidRadioResource && !string.IsNullOrEmpty(scan.Detail),
                "An installation with no parseable localization lost its fatal XML diagnostic.");
            foreach (var (path, bytes) in files) File.WriteAllBytes(path, bytes);
            var repaired = GameScanner.Scan(game);
            CheckReadable(repaired);
            Method("ApplyGameScan").Invoke(vm, [repaired]);
            Check(repaired.SkippedLanguages.Count == 0 && vm.Languages.Any(l => l.FileName == "RadioInfo_DE.xml"),
                "A repaired localization remained excluded on rescan.");
        }
        finally
        {
            ReleaseVm(vm);
        }
    }

    private static void CheckMediaFolders(string root)
    {
        foreach (var name in new[] { "Media", "MediaPC", "flat" })
        {
            var game = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            File.WriteAllBytes(Path.Combine(game, "ForzaHorizon5.exe"), []);
            var originals = name == "flat" ? game : Directory.CreateDirectory(Path.Combine(game, "media", "audio")).FullName;
            var pc = Path.Combine(game, "mediapc");
            var originalXml = Path.Combine(originals, "RadioInfo_EN.xml");
            File.WriteAllText(originalXml, SyntheticChecks.Xml());
            UwpBuildChecks.WriteTemplate(Path.Combine(originals, "R1_Tracks.bank"));
            Check(GameScanner.Scan(game).IsValid && !Directory.Exists(pc), "A read created MediaPC.");
            var archive = Directory.CreateDirectory(Path.Combine(pc, "Audio", "archive")).FullName;
            var archivedXml = Path.Combine(archive, "RadioInfo_EN.xml");
            var archivedBank = Path.Combine(archive, "R1_Tracks.bank");
            var archivedBackup = Path.Combine(Directory.CreateDirectory(Path.Combine(originals, "archive")).FullName, "RadioInfo_EN.xml.bak");
            foreach (var decoy in new[] { archivedXml, archivedBank, archivedBackup }) File.WriteAllText(decoy, "unrelated");
            Check(!BackupService.Has(game) && GameScanner.RadioInfoPathByFile(game, "RadioInfo_EN.xml") == originalXml,
                "An archived file was selected as an overlay or a legacy backup.");
            pc = name == "flat" ? pc : Directory.CreateDirectory(Path.Combine(pc, "audio")).FullName;
            var french = Path.Combine(pc, "RadioInfo_FR.xml");
            var modBank = Path.Combine(pc, "R1_Tracks.bank");
            var unrelated = Path.Combine(pc, "cars.bank");
            File.WriteAllText(french, SyntheticChecks.Xml());
            File.WriteAllText(unrelated, "another mod");
            UwpBuildChecks.WriteTemplate(modBank);
            var visited = new List<string>();
            var scan = ScanResources(game, visited.Add);
            Check(scan is { IsValid: true, LanguageFileCount: 2, BankCount: 1 }
                && visited.Count == 3 && visited.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals([originalXml, french, modBank])
                && string.Equals(GameScanner.BankPath(game, "R1_Tracks"), modBank, StringComparison.OrdinalIgnoreCase) && BackupService.Has(game),
                $"Mixed radio resources were duplicated or omitted in {name}.");
            File.WriteAllText(modBank, "corrupt");
            Check(GameScanner.Scan(game).Issue == GameScanner.GameScanIssue.InvalidRadioResource,
                "A corrupt override silently fell back to Media.");
            Check(BackupService.Restore(game).Restored == 2 && GameScanner.Scan(game).IsValid
                && !File.Exists(modBank) && !File.Exists(french) && File.ReadAllText(unrelated) == "another mod"
                && new[] { archivedXml, archivedBank, archivedBackup }.All(path => File.ReadAllText(path) == "unrelated")
                && !BackupService.Has(game), "Restore all did not clear exactly the radio overrides.");
        }
    }

    private static void CheckPartialRestore(string root)
    {
        var game = Directory.CreateDirectory(Path.Combine(root, "partial-restore")).FullName;
        var media = Directory.CreateDirectory(Path.Combine(game, "Media", "Audio")).FullName;
        var pc = Directory.CreateDirectory(Path.Combine(game, "MediaPC", "Audio")).FullName;
        var xml = Path.Combine(media, "RadioInfo_EN.xml");
        var overlay = Path.Combine(pc, "RadioInfo_EN.xml");
        var backup = xml + ".bak";
        const string clean = "<Radio><RadioStation Number='1' Name='One'/><RadioStation Number='2' Name='Two'/></Radio>";
        File.WriteAllText(backup, clean);
        File.WriteAllText(xml, clean.Replace("One", "legacy1").Replace("Two", "legacy2"));
        File.WriteAllText(overlay, clean.Replace("One", "custom1").Replace("Two", "custom2"));
        var bank = Path.Combine(media, "R1_Tracks.bank");
        UwpBuildChecks.WriteTemplate(bank + ".bak");
        File.WriteAllText(bank, "old modified bank");
        var audioBank = Path.Combine(media, "R1_Tracks.assets.bank");
        UwpBuildChecks.WriteTemplate(audioBank + ".bak");
        var customBank = Path.Combine(pc, "R1_Tracks.bank");
        File.WriteAllText(customBank, "mod bank");

        StationInfo Station(int n) => new(n, n.ToString(), ["Tracks"], new Dictionary<string, string> { ["Tracks"] = $"R{n}_Tracks" });
        using (File.Open(overlay, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try
            {
                BackupService.RestoreStation(game, Station(1));
                throw new InvalidOperationException("Restore accepted a locked overlay.");
            }
            catch (IOException) { }
        }
        Check(File.ReadAllText(bank) == "old modified bank" && File.Exists(bank + ".bak")
            && File.Exists(customBank) && File.Exists(backup), "A failed restore consumed a backup or changed a layer.");
        BackupService.RestoreStation(game, Station(1));
        Check(File.Exists(backup) && !File.Exists(bank + ".bak") && File.Exists(audioBank) && !File.Exists(audioBank + ".bak") && !File.Exists(customBank)
            && File.ReadAllText(xml).Contains("legacy2") && File.ReadAllText(overlay).Contains("custom2")
            && !File.ReadAllText(overlay).Contains("custom1"), "Station restore lost edits on another station or its legacy backup.");
        BackupService.RestoreStation(game, Station(2));
        Check(File.ReadAllText(xml) == clean && !File.Exists(backup) && !File.Exists(overlay)
            && !BackupService.Has(game), "The last restore left a redundant XML or legacy backup.");

        File.Move(xml, backup);
        File.WriteAllText(overlay, clean.Replace("One", "overlay"));
        var catalog = typeof(GameScanner).GetMethod("ReadRadioResources", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [game])!;
        Check(string.Equals((string?)catalog.GetType().GetMethod("OriginalPath")!.Invoke(catalog, [overlay]), backup, StringComparison.OrdinalIgnoreCase),
            "An overlay lost its legacy original when the base XML was absent.");
        File.SetAttributes(backup, FileAttributes.ReadOnly);
        var retained = new List<string>();
        try
        {
            BackupService.Restore(game, retainedBackup: retained.Add);
            Check(File.ReadAllText(xml) == clean && !File.Exists(overlay) && File.Exists(backup)
                && retained.Contains(backup, StringComparer.OrdinalIgnoreCase), "A read-only legacy backup prevented restoration or was silently consumed.");
        }
        finally { File.SetAttributes(backup, FileAttributes.Normal); }
        var blocked = Path.Combine(pc, "FMODBanks");
        File.WriteAllText(blocked, "expected folder");
        File.WriteAllText(overlay, clean.Replace("One", "overlay"));
        try
        {
            BackupService.Restore(game);
            throw new InvalidOperationException("Restore accepted an incomplete catalog.");
        }
        catch (IOException ex) when (ex.Message.Contains(blocked, StringComparison.OrdinalIgnoreCase)) { }
        Check(File.Exists(backup) && File.Exists(overlay), "Incomplete discovery changed the installation.");
        File.Delete(blocked);
        BackupService.Restore(game);
        Check(!File.Exists(backup), "A writable backup was not cleaned on retry.");

        var id = Guid.NewGuid();
        var journal = Path.Combine(game, ".fhre-transaction.json");
        var rolledBackXml = $"{xml}.{id:N}.rollback";
        File.Move(xml, rolledBackXml);
        File.WriteAllText(xml, "partial update");
        File.WriteAllText($"{overlay}.{id:N}.rollback", "deleted override");
        var changes = new[] { new { Target = xml, Existed = true, Delete = false }, new { Target = overlay, Existed = true, Delete = true } };
        File.WriteAllText(journal, JsonSerializer.Serialize(new { Id = id, Settled = false, Changes = changes }));
        var transaction = typeof(BackupService).Assembly.GetType("FH6RB.Services.GameFileTransaction", true)!;
        using var recovery = (IDisposable)Activator.CreateInstance(transaction, Path.Combine(game, "MediaPC"))!;
        Check(File.ReadAllText(xml) == clean && File.ReadAllText(overlay) == "deleted override" && !File.Exists(journal),
            "A new overlay operation missed an interrupted two-layer restore.");
    }

    private static void CheckSettingsPersistence(string root)
    {
        var path = Path.Combine(root, "settings-fixture.json");
        var load = typeof(SettingsService).GetMethod("Load", BindingFlags.NonPublic | BindingFlags.Static,
            null, [typeof(string)], null)!;
        AppSettings Read() => (AppSettings)load.Invoke(null, [path])!;

        Check(Read().SettingsVersion == SettingsService.CurrentSettingsVersion && !File.Exists(path),
            "Loading a missing profile created a settings file.");
        var json = JsonSerializer.Serialize(new AppSettings { GamePath = root, SettingsVersion = SettingsService.CurrentSettingsVersion });
        File.WriteAllText(path, json);
        AppSettings blocked;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            blocked = Read();
            Check(File.Exists(path) && !File.Exists(path + ".corrupt"),
                "An unreadable profile was moved as corrupt.");
        }
        var save = typeof(SettingsService).GetMethod("Save", BindingFlags.NonPublic | BindingFlags.Static,
            null, [typeof(AppSettings), typeof(string)], null)!;
        try
        {
            save.Invoke(null, [blocked, path]);
            throw new InvalidOperationException("A fallback profile accepted writes after a read failure.");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is IOException) { }
        Check(File.ReadAllText(path) == json, "A temporary share violation changed settings on disk.");

        File.WriteAllText(path, """{"SettingsVersion":5,"VorbisQuality":70}""");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var migrated = Read();
            Check(migrated.SettingsVersion == SettingsService.CurrentSettingsVersion && migrated.VorbisQuality == 90,
                "A blocked migration write prevented loading settings.");
        }

        File.WriteAllText(path, """{"SettingsVersion":7,"WindowSizes":null,"GamePath":null}""");
        var nullable = Read();
        Check(nullable.ShuffleStationPlaylists && new AppSettings().ShuffleStationPlaylists,
            "Playlist shuffle did not default to enabled for existing and new settings.");
        nullable.ShuffleStationPlaylists = false;
        save.Invoke(null, [nullable, path]);
        Check(!Read().ShuffleStationPlaylists, "The saved playlist shuffle preference was lost.");
        Check(nullable.WindowSizes is { Count: 0 } && nullable.GamePath == "",
            "Null values in settings were not normalized.");

        File.WriteAllText(path, "{");
        Read();
        Check(File.ReadAllText(path + ".corrupt") == "{" && !File.Exists(path),
            "Invalid JSON was not preserved before resetting settings.");
        Check(MarkerDefaults.Resolve("NaN", 48000, 48000) == -1
            && MarkerDefaults.Resolve("1e999", 48000, 48000) == -1,
            "Non-finite marker defaults were interpreted as positions.");
    }

    private static void CheckGameFileTransaction(string root)
    {
        var folder = Path.Combine(root, "game-transaction");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "ForzaHorizon6.exe"), []);
        var xml = Path.Combine(folder, "RadioInfo_EN.xml");
        File.WriteAllText(xml, SyntheticChecks.Xml());
        var noBanks = GameScanner.Scan(folder);
        Check(!noBanks.IsValid && noBanks.Issue == GameScanner.GameScanIssue.RadioBanksMissing,
            "A game without station banks was accepted.");
        Check(noBanks.ResourceFailures.Count == 0, "A readable XML was blamed for missing banks.");
        File.WriteAllText(xml, "<Radio");
        var missingBanksAndBrokenXml = GameScanner.Scan(folder);
        Check(missingBanksAndBrokenXml.Issue == GameScanner.GameScanIssue.RadioBanksMissing
            && missingBanksAndBrokenXml.ResourceFailures.Single().FileName == "RadioInfo_EN.xml",
            "The scanner skipped XML validation when no banks were present.");
        File.WriteAllText(xml, SyntheticChecks.Xml());

        var bank = Path.Combine(folder, "R1_Tracks.assets.bank");
        File.WriteAllText(bank, "live bank");
        UwpBuildChecks.WriteTemplate(bank + ".bak");
        File.Copy(xml, xml + ".bak");
        File.WriteAllText(xml, "<Radio><RadioStation");
        var station = new StationInfo(1, "Test", ["Tracks"], new Dictionary<string, string> { ["Tracks"] = "R1_Tracks" });
        try
        {
            BackupService.RestoreStation(folder, station);
            throw new InvalidOperationException("A malformed live XML was accepted.");
        }
        catch (IOException)
        {
            Check(File.ReadAllText(bank) == "live bank" && File.ReadAllText(xml) == "<Radio><RadioStation",
                "Failed station restore changed the live bank or XML.");
        }

        var type = typeof(BackupService).Assembly.GetType("FH6RB.Services.GameFileTransaction", throwOnError: true)!;
        using (var transaction = (IDisposable)Activator.CreateInstance(type, folder)!)
        {
            var stage = type.GetMethod("Stage")!;
            var stagedBank = (string)stage.Invoke(transaction, [bank])!;
            File.WriteAllText(stagedBank, "new bank");
            stage.Invoke(transaction, [xml]);
            try
            {
                type.GetMethod("Commit")!.Invoke(transaction, null);
                throw new InvalidOperationException("The transaction committed a missing staged XML.");
            }
            catch (TargetInvocationException ex) when (ex.InnerException is IOException)
            {
                Check(File.ReadAllText(bank) == "live bank" && File.ReadAllText(xml) == "<Radio><RadioStation",
                    "Commit failure did not restore the previous game files.");
            }
        }
        Check(!Directory.EnumerateFiles(folder).Any(path => path.EndsWith(".stage") || path.EndsWith(".rollback")
            || path.EndsWith(".fhre-lock") || path.EndsWith(".fhre-write-lock")), "The failed transaction left staging files behind.");

        CheckInterruptedTransaction(type, folder, bank, xml);
    }

    private static void CheckInterruptedTransaction(Type type, string folder, string bank, string xml)
    {
        var pending = Path.Combine(folder, ".fhre-transaction.json");
        var backup = Path.Combine(folder, "RadioInfo_FR.xml.bak");
        var originalXml = File.ReadAllText(xml);
        var changes = new[]
        {
            new { Target = backup, Existed = false },
            new { Target = bank, Existed = true },
            new { Target = xml, Existed = true },
        };
        var recover = type.GetMethod("RecoverPending")!;

        var id = Guid.NewGuid();
        var stagedXml = $"{xml}.{id:N}.stage";
        var rollback = $"{bank}.{id:N}.rollback";
        File.WriteAllText(backup, "new backup");
        File.WriteAllText(rollback, "live bank");
        File.WriteAllText(bank, "partially committed bank");
        File.WriteAllText(stagedXml, "staged XML");
        File.WriteAllText(pending, JsonSerializer.Serialize(new { Id = id, Settled = false, Changes = changes }));
        recover.Invoke(null, [folder]);

        Check(File.ReadAllText(bank) == "live bank" && File.ReadAllText(xml) == originalXml && !File.Exists(backup),
            "Recovery did not roll back the interrupted bank and its newly created backup.");
        Check(!File.Exists(pending) && !File.Exists(stagedXml) && !File.Exists(rollback),
            "Recovery left temporary files from the interrupted transaction.");

        File.WriteAllText(rollback, "live bank");
        File.WriteAllText(bank, "committed bank");
        File.WriteAllText(xml, "committed XML");
        File.WriteAllText(backup, "committed backup");
        File.WriteAllText(pending, JsonSerializer.Serialize(new { Id = id, Settled = true, Changes = changes }));
        recover.Invoke(null, [folder]);

        Check(File.ReadAllText(bank) == "committed bank" && File.ReadAllText(xml) == "committed XML" && File.Exists(backup),
            "Recovery rolled back a completed transaction.");
        Check(!File.Exists(pending) && !File.Exists(rollback), "Recovery left temporary files from the completed transaction.");

        File.WriteAllText(stagedXml, "prepared XML");
        File.WriteAllText($"{bank}.{id:N}.stage.tmp", "incomplete bank");
        File.WriteAllText(pending, JsonSerializer.Serialize(new { Id = id, Settled = false, Changes = changes, Preparing = true }));
        recover.Invoke(null, [folder]);

        Check(File.ReadAllText(bank) == "committed bank" && File.ReadAllText(xml) == "committed XML" && File.Exists(backup),
            "Preparation recovery changed live game files.");
        Check(!File.Exists(stagedXml) && !File.Exists($"{bank}.{id:N}.stage.tmp") && !File.Exists(pending),
            "Recovery did not remove the interrupted preparation files.");
    }

    private static void CheckMainWindowResourceError(string game)
    {
        var vm = CreateVm(game, "RadioInfo_EN.xml");
        try
        {
            var station = new StationInfo(1, "Test", ["Tracks"], new Dictionary<string, string> { ["Tracks"] = "R1_Tracks" });
            Set(vm, "_selectedStation", station);
            Set(vm, "_selectedVariant", "Tracks");
            Set(vm, "_loadedSelection", (vm.SelectedLanguage!, station.Number, "Tracks"));
            Set(vm, "_loadedBankPath", "R1_Tracks.bank");
            vm.PlaylistLow = false;
            var setError = Method("SetResourceError");
            var changes = new HashSet<string?>();
            vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
            const string error = "Blocked fixture radio resource.";
            setError.Invoke(vm, [error]);
            Check(vm.HasResourceError && !vm.CanBuild && !vm.CanAddTracks && vm.BuildTip == error && vm.AddTracksTip == error,
                "A resource error did not disable main-window actions and replace their tooltips.");
            Check(new[] { nameof(vm.CanBuild), nameof(vm.CanAddTracks), nameof(vm.BuildTip), nameof(vm.AddTracksTip) }.All(changes.Contains),
                "Resource-error changes did not notify every affected main-window action and tooltip.");
            var settings = vm.Settings;
            Set(vm, "<Settings>k__BackingField", null!);
            try
            {
                vm.BuildAsync().GetAwaiter().GetResult();
                Check(vm.Status == error && !vm.IsBuilding, "A direct build did not stop at the resource error before reading settings or files.");
            }
            finally { Set(vm, "<Settings>k__BackingField", settings); }
            changes.Clear();
            setError.Invoke(vm, [null]);
            Check(!vm.HasResourceError && vm.CanBuild == Tools.CanBuild && vm.CanAddTracks == Tools.CanAddTracks,
                "Clearing a resource error did not restore tool-based main-window availability.");
            Check(vm.BuildTip != error && vm.AddTracksTip != error
                && new[] { nameof(vm.CanBuild), nameof(vm.CanAddTracks), nameof(vm.BuildTip), nameof(vm.AddTracksTip) }.All(changes.Contains),
                "Clearing a resource error left stale tooltips or missing notifications.");
        }
        finally { ReleaseVm(vm); }
    }

    private static void CheckSettingsScanDetails(string game)
    {
        var vm = (SettingsWindowViewModel) RuntimeHelpers.GetUninitializedObject(typeof(SettingsWindowViewModel));
        vm.GameLine = "";
        vm.ExeLine = "";
        vm.LangLine = "";
        vm.BankLine = "";
        vm.Error = "";
        var apply = typeof(SettingsWindowViewModel).GetMethod("ApplyGameScan", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMethodException(nameof(SettingsWindowViewModel), "ApplyGameScan");
        var exe = Path.Combine(game, "forza_x64_release_final.exe");
        var changed = new HashSet<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        foreach (var (issue, format) in new[]
        {
            (GameScanner.GameScanIssue.ResourceReadDenied, Str.ErrScanResourceReadDeniedFmt),
            (GameScanner.GameScanIssue.EncryptedResources, Str.ErrScanEncryptedResourcesFmt),
            (GameScanner.GameScanIssue.ResourceReadError, Str.ErrScanResourceReadErrorFmt),
        })
        {
            const string detail = "required-radio-file";
            apply.Invoke(vm, [new GameScanner.GameScanResult(false, issue, detail, exe, 3, 2)]);
            Check(!vm.IsValid && vm.ShowError && vm.HasScanDetails && vm.Error == string.Format(format, detail),
                "Settings scan presentation lost a specific resource-read failure.");
            Check(vm.ExeLine == string.Format(Str.FoundFmt, Path.GetFileName(exe))
                && vm.LangLine == string.Format(Str.LocalizationsFmt, 3)
                && vm.BankLine == string.Format(Str.RadioBanksFmt, 2),
                "Invalid settings scan discarded discovered executable or language/bank counts.");
        }
        Check(changed.Contains(nameof(vm.HasScanDetails)), "Settings scan details did not notify the UI.");
        apply.Invoke(vm, [new GameScanner.GameScanResult(true, GameScanner.GameScanIssue.PartialAccess, "blocked", exe, 3, 2)]);
        Check(vm.IsValid && !vm.ShowError && vm.ShowWarning && vm.Error.Contains("blocked"),
            "Settings hid a partial access warning.");
        var currentSettings = new AppSettings { GamePath = game };
        typeof(SettingsWindowViewModel).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, currentSettings);
        typeof(SettingsWindowViewModel).GetField("_gamePath", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, Path.Combine(game, "another-game"));
        var commit = typeof(SettingsWindowViewModel).GetMethod("TryCommitAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var prompted = false;
        Func<Task<bool>> decline = () =>
        {
            prompted = true;
            return Task.FromResult(false);
        };
        var committed = (Task<bool>) commit.Invoke(vm, [decline])!;
        Check(!committed.GetAwaiter().GetResult() && prompted && !vm.Saved && currentSettings.GamePath == game,
            "Canceling the game path change committed the settings.");
        currentSettings.LoopMinSeconds = double.NaN;
        var approved = (Task<bool>)commit.Invoke(vm, [(Func<Task<bool>>)(() => Task.FromResult(true))])!;
        try
        {
            approved.GetAwaiter().GetResult();
            throw new InvalidOperationException("A non-serializable profile was saved.");
        }
        catch (ArgumentException) { }
        Check(!vm.Saved && currentSettings.GamePath == game && currentSettings.TargetLufs == -23,
            "A failed settings write changed the live profile.");
        apply.Invoke(vm, [new GameScanner.GameScanResult(true, GameScanner.GameScanIssue.None, null, exe, 3, 2)]);
        Check(vm.IsValid && !vm.ShowError && vm.Error.Length == 0 && vm.HasScanDetails,
            "A successful rescan retained the previous resource error or hid discovered details.");
    }

    public static void CheckBlockedInstallation(string game)
    {
        Check(GameScanner.DetectVersion(game) == 3, "The blocked package lost its UWP identity.");
        var result = GameScanner.Scan(game);
        Check(!result.IsValid && result.Issue == GameScanner.GameScanIssue.EncryptedResources,
            "The blocked package was not classified as unreadable encrypted resources: " + JsonSerializer.Serialize(result));
        Check(result.ExePath is not null && result.LanguageFileCount > 0 && result.BankCount > 0,
            "Blocked-package diagnostics lost executable identity or enumerated file counts.");
        Console.WriteLine("Blocked FH3 installation read-only check passed: " + JsonSerializer.Serialize(result));
    }

    private static void ReadOne(string path)
    {
        using var input = File.OpenRead(path);
        input.ReadByte();
    }

    private static bool SamePath(string first, string second) => Path.GetFullPath(first).Equals(Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

    private static void CheckReadable(GameScanner.GameScanResult result)
    {
        Check(result.IsValid && result.Issue == GameScanner.GameScanIssue.None && result.ResourceFailures.Count == 0,
            "Readable resources failed capability scanning: " + JsonSerializer.Serialize(result));
        CheckCounts(result);
    }

    private static void CheckFailure(GameScanner.GameScanResult result, GameScanner.GameScanIssue expected, string target)
    {
        Check(!result.IsValid && result.Issue == expected, "Resource access was misclassified: " + JsonSerializer.Serialize(result));
        CheckCounts(result);
        Check(result.Detail?.Contains(Path.GetFileName(target), StringComparison.OrdinalIgnoreCase) == true,
            "Resource failure diagnostics omitted the inaccessible physical filename.");
    }

    private static void CheckSkippedBank(GameScanner.GameScanResult result, string game, string path)
    {
        Check(result.IsValid && result.BankCount == 1 && result.LanguageFileCount == 3,
            "A broken bank blocked a usable variant of the same station.");
        var failure = result.ResourceFailures.Single();
        Check(failure.Kind == GameScanner.RadioResourceKind.Bank && failure.Issue == GameScanner.GameScanIssue.InvalidRadioResource
            && failure.RelativePath == Path.GetRelativePath(game, path), "The scan omitted the skipped bank diagnostic.");
    }

    private static void CheckCounts(GameScanner.GameScanResult result) => Check(result.ExePath is not null
        && result.LanguageFileCount == 3 && result.BankCount == 2, "Resource access diagnostics lost discovered identity or counts.");
}
