using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FH6RB.Core;

public enum TrackOrigin { Original, Custom }

public sealed class RadioTrack
{
    public required string SoundName { get; init; }
    public required TrackOrigin Origin { get; init; }
    public bool Enabled { get; set; }
    public string? DisplayName { get; set; }
    public string? Artist { get; set; }
    public long SampleLength { get; set; }
    public int SampleRate { get; set; }
    public int SubIndex { get; set; } = -1;
    public bool Replaced { get; set; }
    public bool UsesMilliseconds { get; init; }
    public bool UsesTrackBreakDown { get; init; }
    public ulong? BankId { get; init; }
    public long BankBytes { get; set; }
    public IReadOnlyDictionary<string, long>? Markers { get; set; }

}

public sealed class RadioInfo
{
    private readonly XDocument _doc;
    public XDocument Document => _doc;

    internal byte[] SourceHash { get; }

    private RadioInfo(XDocument doc, byte[] sourceHash)
    {
        _doc = doc;
        SourceHash = sourceHash;
    }

    public static RadioInfo Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream);
        return new RadioInfo(Parse(reader.ReadToEnd()), SHA256.HashData(bytes));
    }

    private static readonly Regex RawAmpersand =
        new(@"<!--[\s\S]*?-->|<!\[CDATA\[[\s\S]*?\]\]>|<\?[\s\S]*?\?>|&(?!amp;|lt;|gt;|quot;|apos;|#\d+;|#x[0-9A-Fa-f]+;)", RegexOptions.Compiled);

    private static XDocument Parse(string xml) => ParseXml(xml, XDocument.Parse);

    internal static XElement ParseElement(string xml) => ParseXml(xml, XElement.Parse);

    private static T ParseXml<T>(string xml, Func<string, T> parse)
    {
        try
        {
            return parse(xml);
        }
        catch (System.Xml.XmlException)
        {
            return parse(EscapeRawAmpersands(xml));
        }
    }

    public const string XmlMarker = "FH6RB";

    internal static string EscapeRawAmpersands(string xml) =>
        RawAmpersand.Replace(xml, match => match.Value == "&" ? "&amp;" : match.Value);

    public void Save(string path) => Save(path, null);

    internal void Save(string path, int? stationNumber)
    {
        if (stationNumber is int number)
        {
            StationByNumber(number)?.RepairDisabledEntries();
        }
        else
        {
            foreach (var station in _doc.Descendants("RadioStation"))
                new RadioStationEditor(station).RepairDisabledEntries();
        }
        if (!_doc.Nodes().OfType<XComment>().Any(c => c.Value.Contains(XmlMarker)))
        {
            _doc.AddFirst(new XComment($" {XmlMarker} edited "));
        }

        Atomic.Write(path, fs => _doc.Save(fs));
    }

    internal IEnumerable<string> CustomSoundNames() =>
        _doc.Descendants("Sample").Select(sample => (string?) sample.Attribute("SoundName"))
            .OfType<string>().Where(name => name.StartsWith(Naming.CustomPrefix, StringComparison.Ordinal))
            .Concat(_doc.Descendants("RadioStation").Select(station => new RadioStationEditor(station))
                .Where(station => station.UsesMilliseconds).SelectMany(station => station.CustomSoundNames()));

    public int MaxCustomSeq() => CustomSoundNames()
        .Select(name => int.TryParse(name[Naming.CustomPrefix.Length..], out var seq) ? seq : -1)
        .DefaultIfEmpty(-1).Max();

    public RadioStationEditor? StationForBank(string bankName)
    {
        var registered = (from st in _doc.Descendants("RadioStation") where st.Descendants("Bank")
            .Any(b => (string?) b.Attribute("Name") == bankName) select new RadioStationEditor(st))
            .FirstOrDefault();
        if (registered is not null)
        {
            return registered;
        }

        var match = Regex.Match(bankName, @"^HZ2_MX_Radio_(\d+)_Tracks$", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out var number)
            ? StationByNumber(number)
            : null;
    }

    public RadioStationEditor? StationByNumber(int number)
    {
        return _doc.Descendants("RadioStation")
            .Where(st => int.TryParse((string?) st.Attribute("Number"), out var value) && value == number)
            .Select(st => new RadioStationEditor(st))
            .FirstOrDefault();
    }

    internal IEnumerable<RadioStationEditor> StationsForBank(string bankName, int? excludedNumber = null)
    {
        foreach (var station in _doc.Descendants("RadioStation"))
        {
            if (excludedNumber is not null && (int?)station.Attribute("Number") == excludedNumber) continue;
            var editor = new RadioStationEditor(station);
            if (editor.TrackBankNames().Contains(bankName, StringComparer.OrdinalIgnoreCase))
                yield return editor;
        }
    }
}

public sealed class RadioStationEditor(XElement station)
{
    private XElement Station => station;
    internal XElement CopyStation() => new(station);
    internal int? Number => (int?)station.Attribute("Number");

    public bool UsesMilliseconds => station.Elements("Playlist")
        .Any(pl => (string?) pl.Attribute("Type") is "FreeroamTracks" or "EventTracks");

    public bool UsesTrackBreakDown => UsesMilliseconds || station.Elements("SampleList")
        .Where(sl => (string?) sl.Attribute("Type") == "Track")
        .SelectMany(sl => sl.Elements("Sample"))
        .Any(sample => sample.Attribute("TrackBreakDown") is not null && sample.Attribute("PostDrop") is null);

    private XElement TrackList => station.Elements("SampleList")
        .First(sl => (string?) sl.Attribute("Type") == "Track");

    private IEnumerable<XElement> MusicPlaylists => UsesMilliseconds
        ? station.Elements("Playlist").Where(pl => (string?) pl.Attribute("Type") is "FreeroamTracks" or "EventTracks")
        : station.Elements("PlayList").Where(pl => (string?) pl.Attribute("Type") is "FreeRoam" or "Event");

    private XElement? FreeRoamPlaylist => MusicPlaylists.FirstOrDefault(pl =>
        (string?) pl.Attribute("Type") == (UsesMilliseconds ? "FreeroamTracks" : "FreeRoam"));

    internal static void ShuffleMusicPlaylists(IEnumerable<RadioStationEditor> stations, Random random)
    {
        var playlists = stations.SelectMany(st => st.MusicPlaylists);
        foreach (var group in playlists.GroupBy(pl => (string?)pl.Attribute("Type")))
        {
            var nameAttribute = group.Key is "FreeroamTracks" or "EventTracks" ? "SoundName" : "Name";
            var lists = group.Select(pl => NamedEntries(pl, nameAttribute).ToArray()).ToArray();
            var keys = lists.SelectMany(entries => entries.Select(entry => entry.Key)).Distinct().ToArray();
            random.Shuffle(keys);
            var rank = keys.Index().ToDictionary(pair => pair.Item, pair => pair.Index);
            foreach (var entries in lists)
            {
                var ordered = entries.OrderBy(entry => rank[entry.Key]).ToArray();
                var entriesByName = entries.GroupBy(entry => entry.Key.Name, entry => entry.Node)
                    .ToDictionary(group => group.Key, group => new Queue<XElement>(group));
                for (var i = 0; i < entries.Length; i++)
                {
                    var next = entriesByName[ordered[i].Key.Name].Dequeue();
                    if (entries[i].Node != next)
                        entries[i].Node.ReplaceWith(new XElement(next));
                }
            }
        }
    }

    private static IEnumerable<((string Name, int Occurrence) Key, XElement Node)> NamedEntries(XElement playlist, string nameAttribute)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in playlist.Elements("Entry"))
        {
            if ((string?)entry.Attribute(nameAttribute) is not { Length: > 0 } name) continue;
            var occurrence = counts.GetValueOrDefault(name);
            counts[name] = occurrence + 1;
            yield return ((name, occurrence), entry);
        }
    }

    private IEnumerable<(XElement Element, XComment? Comment)> TrackNodes()
    {
        if (!UsesMilliseconds)
        {
            var trackList = station.Elements("SampleList").FirstOrDefault(sl => (string?)sl.Attribute("Type") == "Track");
            if (trackList is null) yield break;
            foreach (var sample in trackList.Elements("Sample"))
            {
                yield return (sample, null);
            }
            yield break;
        }

        foreach (var playlist in MusicPlaylists)
        {
            foreach (var entry in playlist.Elements("Entry")) yield return (entry, null);
            foreach (var comment in playlist.Nodes().OfType<XComment>())
            {
                if (ReadDisabledEntry(comment) is { } disabled && disabled.Attribute("SoundName") is not null)
                    yield return (disabled, comment);
            }
        }
    }

    private static XElement? ReadDisabledEntry(XComment comment)
    {
        try
        {
            var entry = RadioInfo.ParseElement(comment.Value.Trim());
            return entry.Name == "Entry" && (entry.Attribute("SoundName") is not null || entry.Attribute("Name") is not null)
                ? entry : null;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string DisabledMarkup(XElement entry) =>
        entry.ToString(SaveOptions.DisableFormatting).Replace("--", "&#45;&#45;", StringComparison.Ordinal);

    internal void RepairDisabledEntries()
    {
        if (!UsesMilliseconds) return;
        foreach (var comment in MusicPlaylists.SelectMany(pl => pl.Nodes().OfType<XComment>()))
        {
            var repaired = RadioInfo.EscapeRawAmpersands(comment.Value);
            if (repaired != comment.Value && ReadDisabledEntry(comment)?.Attribute("SoundName") is not null)
                comment.Value = repaired;
        }
    }

    private IEnumerable<XElement> TrackSamples() => TrackNodes().Select(n => n.Element)
        .DistinctBy(s => (string?) s.Attribute("SoundName"));

    private XElement? FindSample(string soundName) => TrackSamples()
        .FirstOrDefault(s => (string?) s.Attribute("SoundName") == soundName);

    private bool EditSamples(string soundName, Action<XElement> edit)
    {
        var found = false;
        foreach (var (element, comment) in TrackNodes().Where(n => (string?) n.Element.Attribute("SoundName") == soundName).ToList())
        {
            edit(element);
            if (comment is not null)
            {
                comment.Value = DisabledMarkup(element);
            }
            found = true;
        }
        return found;
    }

    public void RegisterBank(string bankName)
    {
        if (UsesMilliseconds)
        {
            return;
        }

        var banks = station.Element("Banks");
        if (banks is null)
        {
            banks = new XElement("Banks");
            station.AddFirst(banks);
        }

        if (!banks.Elements("Bank").Any(b => (string?) b.Attribute("Name") == bankName))
        {
            banks.Add(new XElement("Bank", new XAttribute("Name", bankName)));
        }
    }

    public void UnregisterBank(string bankName)
    {
        if (UsesMilliseconds)
        {
            return;
        }

        var banks = station.Element("Banks");
        if (banks is null)
        {
            return;
        }

        foreach (var b in banks.Elements("Bank").Where(b => (string?) b.Attribute("Name") == bankName).ToList())
        {
            b.Remove();
        }

        if (!banks.Elements("Bank").Any())
        {
            banks.Remove();
        }
    }

    public IEnumerable<string> CustomSoundNames()
    {
        return TrackSamples()
            .Select(s => (string?) s.Attribute("SoundName"))
            .Where(sn => sn is not null && sn.StartsWith(Naming.CustomPrefix))
            .Select(sn => sn!);
    }
    
    public List<RadioTrack> ReadTracks()
    {
        var fr = FreeRoamPlaylist;
        var usesTrackBreakDown = UsesTrackBreakDown;
        
        var live = fr?.Elements("Entry")
            .Select(e => (string?)e.Attribute(UsesMilliseconds ? "SoundName" : "Name"))
            .ToHashSet() ?? [];

        var result = new List<RadioTrack>();
        
        foreach (var s in TrackSamples())
        {
            var sn = (string?) s.Attribute("SoundName");
            
            if (sn is null) continue;
            
            result.Add(new RadioTrack
            {
                SoundName = sn,
                Origin = sn.StartsWith(Naming.CustomPrefix) ? TrackOrigin.Custom : TrackOrigin.Original,
                Enabled = live.Contains(sn),
                DisplayName = (string?) s.Attribute("DisplayName"),
                Artist = (string?) s.Attribute("Artist"),
                SampleLength = (long?) s.Attribute("SampleLength") ?? 0,
                SampleRate = UsesMilliseconds ? 1000 : (int?) s.Attribute("SampleRate") ?? 0,
                Replaced = (string?) s.Attribute("Replaced") == "true",
                UsesMilliseconds = UsesMilliseconds,
                UsesTrackBreakDown = usesTrackBreakDown,
                Markers = ReadMarkers(s),
            });
        }
        return result;
    }

    public int FreeRoamActiveCount()
    {
        var fr = FreeRoamPlaylist;
        return fr is null ? 0 : fr.Elements("Entry").Count();
    }

    internal int FreeRoamActiveCount(IReadOnlySet<ulong> bankIds)
    {
        if (FreeRoamPlaylist is not { } playlist) return 0;
        return NamedEntries(playlist, UsesMilliseconds ? "SoundName" : "Name")
            .Select(entry => Lookup.SoundNameToId(entry.Key.Name)).Distinct().Count(bankIds.Contains);
    }

    public void SetEnabled(string soundName, bool enabled)
    {
        if (!UsesMilliseconds)
        {
            if (FindSample(soundName) is null) return;
            if (FreeRoamPlaylist is { } freeRoam &&
                freeRoam.Elements("Entry").Any(e => (string?) e.Attribute("Name") == soundName) == enabled)
            {
                return;
            }
            var playlists = MusicPlaylists.ToList();
            var hasDisabled = playlists.Any(pl => pl.Nodes().OfType<XComment>()
                .Any(c => (string?) ReadDisabledEntry(c)?.Attribute("Name") == soundName));
            foreach (var playlist in playlists)
            {
                if (enabled) EnableIn(playlist, soundName, !hasDisabled);
                else DisableIn(playlist, soundName);
            }
            return;
        }
        var template = FindSample(soundName);
        foreach (var playlist in MusicPlaylists)
        {
            var entries = playlist.Elements("Entry").Where(e => (string?) e.Attribute("SoundName") == soundName).ToList();
            var disabled = playlist.Nodes().OfType<XComment>()
                .Where(c => (string?) ReadDisabledEntry(c)?.Attribute("SoundName") == soundName).ToList();
            if (enabled)
            {
                if (entries.Count == 0)
                {
                    if (disabled.Count > 0)
                    {
                        disabled[0].ReplaceWith(ReadDisabledEntry(disabled[0])!);
                        disabled.RemoveAt(0);
                    }
                    else if (template is not null && (ReferenceEquals(playlist, FreeRoamPlaylist)
                             || soundName.StartsWith(Naming.CustomPrefix, StringComparison.Ordinal)))
                    {
                        playlist.Add(new XElement(template));
                    }
                }
                disabled.Remove();
            }
            else
            {
                foreach (var entry in entries)
                {
                    entry.ReplaceWith(new XComment(DisabledMarkup(entry)));
                }
            }
        }
    }

    private static void DisableIn(XElement playlist, string name, bool preserveEntry = true)
    {
        foreach (var e in playlist.Elements("Entry")
                     .Where(e => (string?)e.Attribute("Name") == name).ToList())
        {
            if (preserveEntry) e.ReplaceWith(new XComment(DisabledMarkup(e)));
            else e.Remove();
        }
        if (preserveEntry) return;
        foreach (var c in playlist.Nodes().OfType<XComment>()
                     .Where(c => (string?) ReadDisabledEntry(c)?.Attribute("Name") == name).ToList())
        {
            c.Remove();
        }
    }

    private static void EnableIn(XElement playlist, string name, bool createIfMissing = true)
    {
        var active = playlist.Elements("Entry").Any(e => (string?) e.Attribute("Name") == name);
        foreach (var c in playlist.Nodes().OfType<XComment>()
                     .Where(c => (string?) ReadDisabledEntry(c)?.Attribute("Name") == name).ToList())
        {
            if (active) c.Remove();
            else c.ReplaceWith(ReadDisabledEntry(c)!);
        }
        if (createIfMissing && playlist.Elements("Entry").All(e => (string?) e.Attribute("Name") != name))
        {
            playlist.Add(new XElement("Entry", new XAttribute("Name", name)));
        }
    }

    public RadioTrack AddCustom(string soundName, long sampleLength, int sampleRate, string? displayName, string? artist,
        bool preserveMarkers = false, int previousRate = 0)
    {
        if (!soundName.StartsWith(Naming.CustomPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"AddCustom expects a custom SoundName ('{Naming.CustomPrefix}...')");
        }
        if (!EditSamples(soundName, s => ConfigureCustom(s, soundName, sampleLength, sampleRate, displayName, artist,
                preserveArtist: true, preserveMarkers: preserveMarkers, previousRate: previousRate)))
        {
            var template = TrackSamples().FirstOrDefault()
                ?? throw new InvalidOperationException("no template track to clone");
            var sample = new XElement(template);
            ConfigureCustom(sample, soundName, sampleLength, sampleRate, displayName ?? soundName, artist);
            if (UsesMilliseconds)
            {
                foreach (var playlist in MusicPlaylists)
                {
                    playlist.Add(new XElement(sample));
                }
            }
            else
            {
                TrackList.Add(sample);
            }
        }
        SetEnabled(soundName, true);
        return new RadioTrack
        {
            SoundName = soundName, Origin = TrackOrigin.Custom, Enabled = true,
            DisplayName = displayName ?? soundName, Artist = artist,
            SampleLength = sampleLength, SampleRate = sampleRate, UsesMilliseconds = UsesMilliseconds,
            UsesTrackBreakDown = UsesTrackBreakDown,
        };
    }

    private void ConfigureCustom(XElement sample, string soundName, long sampleLength, int sampleRate, string? displayName,
        string? artist, bool preserveArtist = false, bool preserveMarkers = false, int previousRate = 0)
    {
        sample.SetAttributeValue("SoundName", soundName);
        if (displayName is not null)
        {
            sample.SetAttributeValue("DisplayName", displayName);
        }

        if (artist is not null || !preserveArtist)
        {
            sample.SetAttributeValue("Artist", artist);
        }

        if (sample.Attribute("IsXCloudModeSafe") is not null)
        {
            sample.SetAttributeValue("IsXCloudModeSafe", "true");
        }
        sample.SetAttributeValue("Replaced", null);
        SetAudioTiming(sample, sampleLength, sampleRate, preserveMarkers, previousRate);
    }

    public static readonly string[] MarkerNames =
    [
        "VeryStart", "TrackStart", "End",
        "DJDrop", "TrackDrop", "DJSegment", "PostDrop", "TrackBreakDown", "DJStart", "StingerStart",
        "TrackLoopStart", "TrackLoopEnd", "PostRaceLoopStart", "PostRaceLoopEnd",
        "Loop1Start", "Loop1End", "Loop2Start", "Loop2End", "Loop3Start", "Loop3End",
        "Loop4Start", "Loop4End", "Loop5Start", "Loop5End",
        "Section1", "Section2", "Section3", "Section4", "Section5",
        "BinkTransition",
    ];

    private static readonly HashSet<string> MillisecondMarkerNames =
        ["TrackStart", "DJDrop", "TrackDrop", "TrackBreakDown", "StingerStart", "DJStart", "End"];

    public static Dictionary<string, long> ComputeAutoMarkers(long sampleLength) =>
        ComputeAutoMarkers(sampleLength, 48000);

    public static Dictionary<string, long> ComputeAutoMarkers(long sampleLength, int sampleRate) =>
        MarkerDefaults.Compute(sampleLength, sampleRate);

    public static Dictionary<string, long> ComputeAutoMarkers(long sampleLength, int sampleRate, bool usesMilliseconds,
        bool usesTrackBreakDown = false)
    {
        var markers = ComputeAutoMarkers(sampleLength, sampleRate);
        if (usesMilliseconds || usesTrackBreakDown)
        {
            UseNativeBreakdown(markers);
        }
        if (!usesMilliseconds)
        {
            return markers;
        }

        if (markers.TryGetValue("DJStart", out var dj))
        {
            markers["StingerStart"] = dj < 0 ? -1 : Math.Max(0, dj - sampleRate);
        }
        var result = markers.Where(m => MillisecondMarkerNames.Contains(m.Key)).ToDictionary();
        foreach (var name in MillisecondMarkerNames)
        {
            result.TryAdd(name, -1);
        }

        return result;
    }

    public static void ApplyXmlMarkerRules(IDictionary<string, long> markers, long sampleLength, bool preserveExplicit = false)
    {
        if (sampleLength > 0)
        {
            var last = sampleLength - 1;
            foreach (var key in markers.Keys.ToList())
                if (markers[key] > last) markers[key] = last;
        }
        if (markers.TryGetValue("DJStart", out var dj) && !(preserveExplicit && markers.ContainsKey("StingerStart")))
        {
            markers["StingerStart"] = dj < 0 ? -1 : Math.Max(0, dj - 1000);
        }

        if (markers.TryGetValue("PostDrop", out var pdForBreak) && !(preserveExplicit && markers.ContainsKey("TrackBreakDown")))
        {
            markers["TrackBreakDown"] = pdForBreak;
        }
    }

    public static Dictionary<string, long> ReadMarkers(XElement sample)
    {
        var result = new Dictionary<string, long>();

        foreach (var mk in sample.Elements("Marker"))
        {
            var n = (string?) mk.Attribute("Name");
            if (n is not null && long.TryParse((string?) mk.Attribute("Position"), out var p))
            {
                result[n] = p;
            }
        }

        foreach (var name in MarkerNames)
        {
            if (!result.ContainsKey(name) && long.TryParse((string?) sample.Attribute(name), out var p))
            {
                result[name] = p;
            }
        }

        return result;
    }

    public bool SetMarkers(string soundName, IReadOnlyDictionary<string, long> markers, int sampleRate = 0, bool preserveExplicit = false)
    {
        var usesTrackBreakDown = UsesTrackBreakDown;
        return EditSamples(soundName, sample =>
        {
            var targetRate = UsesMilliseconds ? 1000 : (int?) sample.Attribute("SampleRate") ?? sampleRate;
            var positions = markers.ToDictionary(m => m.Key,
                m => sampleRate > 0 && targetRate > 0 ? ScalePosition(m.Value, sampleRate, targetRate) : m.Value);
            if (usesTrackBreakDown)
            {
                UseNativeBreakdown(positions);
            }
            if (UsesMilliseconds)
            {
                positions = positions.Where(m => MillisecondMarkerNames.Contains(m.Key)).ToDictionary();
                ClampMarkers(positions, (long?) sample.Attribute("SampleLength") ?? 0);
            }
            else
            {
                ApplyXmlMarkerRules(positions, (long?) sample.Attribute("SampleLength") ?? 0, preserveExplicit);
            }
            if (usesTrackBreakDown && positions.ContainsKey("TrackBreakDown"))
            {
                NormalizeBreakdownSchema(sample, true);
            }
            WriteMarkers(sample, positions);
        });
    }

    private static void UseNativeBreakdown(IDictionary<string, long> markers)
    {
        if (!markers.ContainsKey("TrackBreakDown") && markers.TryGetValue("PostDrop", out var value))
        {
            markers["TrackBreakDown"] = value;
        }
        markers.Remove("PostDrop");
    }

    private static void NormalizeBreakdownSchema(XElement sample, bool usesTrackBreakDown)
    {
        var target = usesTrackBreakDown ? "TrackBreakDown" : "PostDrop";
        var source = usesTrackBreakDown ? "PostDrop" : "TrackBreakDown";
        if (sample.Attribute(target) is null && sample.Attribute(source) is { } attribute)
        {
            sample.SetAttributeValue(target, attribute.Value);
        }
        if (usesTrackBreakDown)
        {
            sample.SetAttributeValue(source, null);
        }
        foreach (var marker in sample.Elements("Marker").Where(m => (string?) m.Attribute("Name") == source).ToList())
        {
            if (!sample.Elements("Marker").Any(m => (string?) m.Attribute("Name") == target))
            {
                var copy = new XElement(marker);
                copy.SetAttributeValue("Name", target);
                sample.Add(copy);
            }
            if (usesTrackBreakDown)
            {
                marker.Remove();
            }
        }
    }

    private bool UsesTrackBreakDownForCopy(RadioStationEditor reference) => UsesTrackBreakDown ||
        !station.Elements("SampleList").Where(sl => (string?) sl.Attribute("Type") == "Track")
            .SelectMany(sl => sl.Elements("Sample")).Any() && reference.UsesTrackBreakDown;

    private static void ClampMarkers(IDictionary<string, long> markers, long length)
    {
        if (length <= 0)
        {
            return;
        }

        foreach (var name in markers.Keys.ToList())
        {
            if (markers[name] > length)
            {
                markers[name] = length;
            }
        }
    }

    private static void WriteMarkers(XElement sample, IReadOnlyDictionary<string, long> markers)
    {
        var markerElements = sample.Elements("Marker").ToLookup(m => (string?)m.Attribute("Name"));
        foreach (var (name, position) in markers)
        {
            var known = MarkerNames.Contains(name, StringComparer.Ordinal);
            var attribute = known ? sample.Attribute(name) : null;
            attribute?.SetValue(position);
            foreach (var existing in markerElements[name])
                existing.SetAttributeValue("Position", position);
            if (attribute is null && !markerElements.Contains(name) && known)
            {
                if (markerElements.Count == 0) sample.SetAttributeValue(name, position);
                else sample.Add(new XElement("Marker", new XAttribute("Name", name), new XAttribute("Position", position)));
            }
        }
    }

    public IReadOnlyDictionary<string, long>? GetMarkers(string soundName, int sampleRate = 0)
    {
        var sample = FindSample(soundName);
        if (sample is null) return null;
        var markers = ReadMarkers(sample);
        var sourceRate = UsesMilliseconds ? 1000 : (int?) sample.Attribute("SampleRate") ?? sampleRate;
        return sampleRate > 0 && sourceRate > 0 && sourceRate != sampleRate
            ? markers.ToDictionary(m => m.Key, m => ScalePosition(m.Value, sourceRate, sampleRate))
            : markers;
    }

    public bool ResetMarkersAuto(string soundName, long sampleLength, int sampleRate = 0)
    {
        return EditSamples(soundName, sample => ApplyCustomMarkers(sample, sampleLength, UsesMilliseconds, sampleRate, UsesTrackBreakDown));
    }

    public bool ApplyReplacement(string soundName, long sampleLength, int sampleRate, bool preserveMarkers = false, int previousRate = 0)
    {
        return EditSamples(soundName, sample =>
        {
            sample.SetAttributeValue("Replaced", "true");
            SetAudioTiming(sample, sampleLength, sampleRate, preserveMarkers, previousRate);
        });
    }

    internal bool RestoreSharedTiming(string soundName, long frames, int rate, bool replaced)
    {
        return EditSamples(soundName, sample =>
        {
            if ((long?)sample.Attribute("SampleLength") != XmlLength(frames, rate)
                || !UsesMilliseconds && (int?)sample.Attribute("SampleRate") != rate)
                SetAudioTiming(sample, frames, rate, preserveMarkers: true);
            if (replaced != ((string?)sample.Attribute("Replaced") == "true"))
                sample.SetAttributeValue("Replaced", replaced ? "true" : null);
        });
    }

    private void SetAudioTiming(XElement sample, long sampleLength, int sampleRate, bool preserveMarkers, int previousRate = 0)
    {
        var xmlLength = XmlLength(sampleLength, sampleRate);
        var milliseconds = UsesMilliseconds;
        if (preserveMarkers)
        {
            var oldRate = (int?)sample.Attribute("SampleRate");
            RescaleMarkers(sample, xmlLength, sampleRate, oldRate is > 0 ? oldRate.Value : previousRate, milliseconds);
        }
        sample.SetAttributeValue("SampleLength", xmlLength);
        sample.SetAttributeValue("SampleRate", milliseconds ? null : sampleRate);
        if (!preserveMarkers) ApplyCustomMarkers(sample, sampleLength, milliseconds, sampleRate, UsesTrackBreakDown);
        sample.Elements("BPM").Remove();
    }

    private static void RescaleMarkers(XElement sample, long xmlLength, int sampleRate, int oldRate, bool milliseconds)
    {
        var rescale = !milliseconds && oldRate > 0 && sampleRate > 0 && oldRate != sampleRate;
        var last = milliseconds ? xmlLength : Math.Max(0, xmlLength - 1);
        var positions = sample.Attributes().Where(a => MarkerNames.Contains(a.Name.LocalName))
            .Concat(sample.Elements("Marker").Attributes("Position"));
        foreach (var attribute in positions)
        {
            if (!long.TryParse(attribute.Value, out var position) || position < 0) continue;
            var scaled = rescale
                ? Math.Round(position * (decimal)sampleRate / oldRate, MidpointRounding.AwayFromZero) : position;
            var bounded = (long)Math.Min(scaled, last);
            if (position != bounded) attribute.SetValue(bounded);
        }
    }

    public bool ClearReplacement(string soundName)
    {
        return EditSamples(soundName, s => s.SetAttributeValue("Replaced", null));
    }

    public bool SetSampleMeta(string soundName, string? displayName, string? artist, bool clearMissingArtist = false)
    {
        return EditSamples(soundName, sample =>
        {
            if (displayName is not null)
            {
                sample.SetAttributeValue("DisplayName", displayName);
            }

            if (artist is not null || clearMissingArtist)
            {
                sample.SetAttributeValue("Artist", artist);
            }
        });
    }

    public (string? DisplayName, string? Artist)? GetSampleMeta(string soundName)
    {
        var s = FindSample(soundName);
        if (s is null) return null;
        return ((string?) s.Attribute("DisplayName"), (string?) s.Attribute("Artist"));
    }

    private long XmlLength(long sampleLength, int sampleRate)
    {
        if (sampleLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleLength));
        }

        return UsesMilliseconds && sampleRate > 0 ? ScalePosition(sampleLength, sampleRate, 1000) : sampleLength;
    }

    internal static long ScalePosition(long position, int sourceRate, int destinationRate) =>
        position < 0 ? position : checked((long) Math.Round(position * (decimal) destinationRate / sourceRate, MidpointRounding.AwayFromZero));

    private static void ApplyCustomMarkers(XElement sample, long sampleLength, bool usesMilliseconds, int sampleRate = 0,
        bool usesTrackBreakDown = false)
    {
        if (usesMilliseconds)
        {
            var markerRate = sampleRate > 0 ? sampleRate : 1000;
            var positions = ComputeAutoMarkers(sampleLength, markerRate, true)
                .ToDictionary(m => m.Key, m => ScalePosition(m.Value, markerRate, 1000));
            var xmlLength = (long?) sample.Attribute("SampleLength") ?? ScalePosition(sampleLength, markerRate, 1000);
            ClampMarkers(positions, xmlLength);

            foreach (var marker in MarkerNames.Where(n => !MillisecondMarkerNames.Contains(n)))
            {
                sample.SetAttributeValue(marker, null);
            }

            WriteMarkers(sample, positions);
            return;
        }

        var rate = int.TryParse((string?) sample.Attribute("SampleRate"), out var r) && r > 0 ? r : 48000;
        var pos = ComputeAutoMarkers(sampleLength, rate, false, usesTrackBreakDown);
        ApplyXmlMarkerRules(pos, sampleLength);
        if (usesTrackBreakDown)
        {
            NormalizeBreakdownSchema(sample, true);
        }
        foreach (var attr in sample.Attributes().Where(a => MarkerNames.Contains(a.Name.LocalName)))
            if (!pos.ContainsKey(attr.Name.LocalName)) attr.SetValue(-1);
        foreach (var marker in sample.Elements("Marker"))
            if ((string?)marker.Attribute("Name") is not { } name || !pos.ContainsKey(name))
                marker.SetAttributeValue("Position", -1);
        WriteMarkers(sample, pos);
    }

    public void RemoveCustom(string soundName)
    {
        if (!soundName.StartsWith(Naming.CustomPrefix))
        {
            throw new InvalidOperationException("refusing to remove a non-custom (original) track");
        }

        PurgeSoundName(soundName);
    }

    public IEnumerable<string> TrackBankNames()
    {
        if (UsesMilliseconds)
        {
            return (int?) station.Attribute("Number") is { } number
                ? [$"HZ2_MX_Radio_{number:00}_Tracks"]
                : [];
        }

        return station.Element("Banks")?
                   .Elements("Bank")
                   .Select(b => (string?) b.Attribute("Name"))
                   .Where(n => n is not null && Regex.IsMatch(n, @"^R\d+_Tracks(_|$)", RegexOptions.IgnoreCase))
                   .Select(n => n!) ?? [];
    }

    public int ReconcileTracks(IReadOnlySet<ulong> bankIds, Func<string, ulong> hash, Action<string>? log = null) =>
        ReconcileTracks(bankIds, hash, log, null);

    internal int ReconcileTracks(IReadOnlySet<ulong> bankIds, Func<string, ulong> hash, Action<string>? log,
        IReadOnlySet<ulong>? candidates)
    {
        var removed = 0;

        foreach (var s in TrackSamples().ToList())
        {
            var sn = (string?) s.Attribute("SoundName");
            if (sn is null)
            {
                continue;
            }
            var id = hash(sn);
            if (bankIds.Contains(id) || candidates is not null && !candidates.Contains(id)) continue;

            PurgeSoundName(sn);
            removed++;
            log?.Invoke($"reconcile: removed dangling '{sn}'");
        }

        return removed;
    }

    private void PurgeSoundName(string soundName)
    {
        foreach (var (element, comment) in TrackNodes().Where(n => (string?) n.Element.Attribute("SoundName") == soundName).ToList())
        {
            if (comment is not null)
            {
                comment.Remove();
            }
            else
            {
                element.Remove();
            }
        }

        if (UsesMilliseconds)
        {
            return;
        }

        foreach (var playlist in MusicPlaylists)
        {
            DisableIn(playlist, soundName, preserveEntry: false);
        }
    }

    internal bool IsEnabled(string soundName)
    {
        var fr = FreeRoamPlaylist;
        return fr?.Elements("Entry").Any(e => (string?) e.Attribute(UsesMilliseconds ? "SoundName" : "Name") == soundName) == true;
    }

    public bool RestoreTrackFrom(RadioStationEditor reference, string soundName) =>
        RestoreTrackFrom(reference, soundName, soundName);

    internal bool RestoreTrackFrom(RadioStationEditor reference, string soundName, string targetName)
    {
        var sample = reference.FindSample(soundName);
        if (sample is null)
        {
            return false;
        }

        if (ReferenceEquals(station, reference.Station) && soundName == targetName)
        {
            return true;
        }

        if (UsesMilliseconds != reference.UsesMilliseconds
            && (UsesMilliseconds || station.Elements("SampleList").Any(sl => (string?) sl.Attribute("Type") == "Track")))
        {
            throw new InvalidOperationException("Cannot restore a track from a different radio XML format.");
        }

        var sourcePlaylists = reference.MusicPlaylists.Select(p => new XElement(p)).ToList();
        var usesTrackBreakDown = UsesTrackBreakDownForCopy(reference);
        if (UsesMilliseconds || station.Elements("SampleList").Any(sl => (string?) sl.Attribute("Type") == "Track"))
        {
            PurgeSoundName(targetName);
        }

        if (!reference.UsesMilliseconds)
        {
            var trackList = station.Elements("SampleList").FirstOrDefault(sl => (string?) sl.Attribute("Type") == "Track");
            if (trackList is null)
            {
                trackList = new XElement(reference.TrackList.Name, reference.TrackList.Attributes());
                station.Add(trackList);
            }

            var restored = new XElement(sample);
            restored.SetAttributeValue("SoundName", targetName);
            if (usesTrackBreakDown != reference.UsesTrackBreakDown)
                NormalizeBreakdownSchema(restored, usesTrackBreakDown);
            trackList.Add(restored);
        }

        var nameAttribute = reference.UsesMilliseconds ? "SoundName" : "Name";
        foreach (var source in sourcePlaylists)
        {
            var nodes = source.Nodes().Where(node => node switch
            {
                XElement entry => (string?) entry.Attribute(nameAttribute) == soundName,
                XComment comment => (string?) ReadDisabledEntry(comment)?.Attribute(nameAttribute) == soundName,
                _ => false,
            }).ToList();
            if (nodes.Count == 0)
            {
                continue;
            }

            var playlist = station.Elements(source.Name)
                .FirstOrDefault(p => (string?) p.Attribute("Type") == (string?) source.Attribute("Type"));
            if (playlist is null)
            {
                playlist = new XElement(source.Name, source.Attributes());
                station.Add(playlist);
            }

            foreach (var node in nodes)
            {
                if (node is XElement entry)
                {
                    var copy = new XElement(entry);
                    copy.SetAttributeValue(nameAttribute, targetName);
                    playlist.Add(copy);
                }
                else if (node is XComment comment)
                {
                    if (soundName == targetName) playlist.Add(new XComment(comment.Value));
                    else
                    {
                        var copy = ReadDisabledEntry(comment)!;
                        copy.SetAttributeValue(nameAttribute, targetName);
                        playlist.Add(new XComment(DisabledMarkup(copy)));
                    }
                }
            }
        }

        return true;
    }

    private static readonly string[] AudioDimensions = ["SampleLength", "SampleRate", "Replaced"];
    private static readonly string[] AudioElements = ["Marker", "BPM"];

    internal bool SameAudioFields(RadioStationEditor reference, string soundName)
    {
        var current = RowsByList(soundName);
        var originals = reference.RowsByList(soundName);
        if (current.Count == 0 || current.Count != originals.Count) return false;
        foreach (var group in current)
        {
            var source = originals[group.Key];
            if (group.Count() != source.Count()) return false;
            foreach (var (row, prior) in group.Zip(source))
            {
                if (AudioDimensions.Concat(MarkerNames).Any(name => row.Element.Attribute(name)?.Value != prior.Element.Attribute(name)?.Value)
                    || AudioElements.Any(name => !row.Element.Elements(name).SequenceEqual(prior.Element.Elements(name), XNode.EqualityComparer)))
                    return false;
            }
        }
        return true;
    }

    private ILookup<string, (XElement Element, XComment? Comment)> RowsByList(string soundName) =>
        TrackNodes().Where(row => (string?)row.Element.Attribute("SoundName") == soundName)
            .OrderBy(row => (XNode?)row.Comment ?? row.Element, XNode.DocumentOrderComparer)
            .ToLookup(row => (string?)(row.Comment?.Parent ?? row.Element.Parent)?.Attribute("Type") ?? "");

    internal bool RestoreAudioFieldsFrom(RadioStationEditor reference, string soundName, bool restoreMarkers)
    {
        return EditFromReference(reference, soundName, (original, sample) =>
        {
            if (!restoreMarkers && AudioDimensions.All(attribute => sample.Attribute(attribute)?.Value == original.Attribute(attribute)?.Value))
                return;

            foreach (var attribute in AudioDimensions.Concat(MarkerNames))
                sample.SetAttributeValue(attribute, original.Attribute(attribute)?.Value);

            foreach (var name in AudioElements) CopyElements(original, sample, name);
        });
    }

    internal void RestoreTempoFrom(RadioStationEditor reference, string soundName)
    {
        EditFromReference(reference, soundName, (original, sample) => CopyElements(original, sample, "BPM"));
    }

    internal void RestoreOriginalMarkersFrom(RadioStationEditor reference, string soundName)
    {
        EditFromReference(reference, soundName, (original, sample) =>
        {
            foreach (var name in MarkerNames)
                sample.SetAttributeValue(name, original.Attribute(name)?.Value);
            foreach (var name in AudioElements) CopyElements(original, sample, name);
            if ((long?)sample.Attribute("SampleLength") is { } length &&
                ((long?)original.Attribute("SampleLength") != length ||
                 (int?)sample.Attribute("SampleRate") != (int?)original.Attribute("SampleRate")))
                RescaleMarkers(sample, length, (int?)sample.Attribute("SampleRate") ?? 0,
                    (int?)original.Attribute("SampleRate") ?? 0, UsesMilliseconds);
        });
    }

    private bool EditFromReference(RadioStationEditor reference, string soundName, Action<XElement, XElement> edit)
    {
        var originals = reference.RowsByList(soundName);
        var found = false;
        foreach (var group in RowsByList(soundName))
        {
            foreach (var (row, original) in group.Zip(originals[group.Key]))
            {
                edit(original.Element, row.Element);
                if (row.Comment is not null) row.Comment.Value = DisabledMarkup(row.Element);
                found = true;
            }
        }
        return found;
    }

    private static void CopyElements(XElement source, XElement target, string name)
    {
        var expected = source.Elements(name).ToArray();
        var current = target.Elements(name).ToArray();
        if (current.SequenceEqual(expected, XNode.EqualityComparer)) return;
        if (current.Length > 0) current[0].AddBeforeSelf(expected.Select(node => new XElement(node)));
        else target.Add(expected.Select(node => new XElement(node)));
        foreach (var node in current) node.Remove();
    }

    private static List<XNode> ModernPlaylistNodes(XElement playlist, string soundName) => playlist.Nodes()
        .Where(node => node switch
        {
            XElement entry => (string?) entry.Attribute("Name") == soundName,
            XComment comment => (string?) ReadDisabledEntry(comment)?.Attribute("Name") == soundName,
            _ => false,
        }).ToList();

    private static XNode CopyPlaylistNode(XNode node) => node switch
    {
        XElement entry => new XElement(entry),
        XComment comment => new XComment(comment.Value),
        _ => throw new InvalidOperationException("Unsupported playlist node."),
    };

    internal void RestorePlaylistOrderFrom(RadioStationEditor reference, ILookup<string, string> restoredNames)
    {
        var nameAttribute = UsesMilliseconds ? "SoundName" : "Name";
        string? EntryName(XNode node) => node switch
        {
            XElement entry when entry.Name == "Entry" => (string?)entry.Attribute(nameAttribute),
            XComment comment => (string?)ReadDisabledEntry(comment)?.Attribute(nameAttribute),
            _ => null,
        };

        var targets = MusicPlaylists.ToLookup(pl => (string?)pl.Attribute("Type"));
        foreach (var group in reference.MusicPlaylists.GroupBy(pl => (string?)pl.Attribute("Type")))
        foreach (var (source, target) in group.Zip(targets[group.Key]))
        {
            var current = target.Nodes().ToArray();
            var byName = current.Select(node => (Name: EntryName(node), Node: node))
                .Where(entry => entry.Name is not null).GroupBy(entry => entry.Name!, entry => entry.Node)
                .ToDictionary(entries => entries.Key, entries => new Queue<XNode>(entries));
            var ordered = new List<XNode>();
            foreach (var name in source.Nodes().Select(EntryName).OfType<string>())
            {
                foreach (var targetName in restoredNames[name].DefaultIfEmpty(name))
                    if (byName.TryGetValue(targetName, out var entries) && entries.TryDequeue(out var entry))
                        ordered.Add(entry);
            }

            var matched = ordered.ToHashSet();
            foreach (var (slot, next) in current.Where(matched.Contains).Zip(ordered))
                if (slot != next) slot.ReplaceWith(CopyPlaylistNode(next));
        }
    }

    private static void SyncModernPlaylist(XElement target, XElement? source, string soundName)
    {
        var current = ModernPlaylistNodes(target, soundName);
        List<XNode> expected = source is not null ? ModernPlaylistNodes(source, soundName) : [];
        if (current.Count == expected.Count && current.Zip(expected).All(pair => XNode.DeepEquals(pair.First, pair.Second)))
        {
            return;
        }
        var copies = expected.Select(CopyPlaylistNode).ToArray();
        if (current.Count > 0)
        {
            current[0].AddBeforeSelf(copies);
            foreach (var node in current) node.Remove();
        }
        else
        {
            target.Add(copies);
        }
    }

    private void SyncModernCustomFrom(RadioStationEditor reference, XElement sample, bool usesTrackBreakDown)
    {
        var soundName = (string) sample.Attribute("SoundName")!;
        var copy = new XElement(sample);
        NormalizeBreakdownSchema(copy, usesTrackBreakDown);
        var existing = TrackList.Elements("Sample")
            .Where(s => (string?) s.Attribute("SoundName") == soundName).ToList();
        if (existing.Count > 0)
        {
            if (!XNode.DeepEquals(existing[0], copy)) existing[0].ReplaceWith(copy);
            foreach (var duplicate in existing.Skip(1)) duplicate.Remove();
        }
        else
        {
            TrackList.Add(copy);
        }

        var targets = MusicPlaylists.ToList();
        var sources = reference.MusicPlaylists.ToList();
        foreach (var source in sources)
        {
            var target = targets.FirstOrDefault(p => (string?) p.Attribute("Type") == (string?) source.Attribute("Type"));
            if (target is null && ModernPlaylistNodes(source, soundName).Count > 0)
            {
                target = new XElement(source.Name, source.Attributes());
                station.Add(target);
                targets.Add(target);
            }
            if (target is not null) SyncModernPlaylist(target, source, soundName);
        }
        foreach (var target in targets.Where(t => sources.All(s => (string?) s.Attribute("Type") != (string?) t.Attribute("Type"))))
        {
            SyncModernPlaylist(target, null, soundName);
        }
    }

    public void SyncCustomsFrom(RadioStationEditor reference) => SyncCustomsFrom(reference, null);

    internal void SyncCustomsFrom(RadioStationEditor reference, IReadOnlySet<ulong>? candidates)
    {
        if (ReferenceEquals(station, reference.Station))
        {
            return;
        }
        bool Includes(string soundName) => candidates is null || candidates.Contains(Lookup.SoundNameToId(soundName));
        var referenceSamples = reference.TrackSamples()
            .Where(s => (string?)s.Attribute("SoundName") is { } name &&
                name.StartsWith(Naming.CustomPrefix, StringComparison.Ordinal) && Includes(name)).ToList();
        var referenceNames = referenceSamples.Select(s => (string) s.Attribute("SoundName")!).ToHashSet(StringComparer.Ordinal);
        var usesTrackBreakDown = UsesTrackBreakDownForCopy(reference);
        foreach (var soundName in CustomSoundNames().Where(sn => Includes(sn) && !referenceNames.Contains(sn)).ToList())
        {
            PurgeSoundName(soundName);
        }
        foreach (var sample in referenceSamples)
        {
            var soundName = (string) sample.Attribute("SoundName")!;
            if (!UsesMilliseconds && !reference.UsesMilliseconds)
            {
                SyncModernCustomFrom(reference, sample, usesTrackBreakDown);
                continue;
            }
            PurgeSoundName(soundName);
            if (UsesMilliseconds && reference.UsesMilliseconds)
            {
                foreach (var playlist in MusicPlaylists)
                {
                    var source = reference.MusicPlaylists.FirstOrDefault(p => (string?) p.Attribute("Type") == (string?) playlist.Attribute("Type"));
                    if (source is null)
                    {
                        continue;
                    }

                    foreach (var node in source.Nodes())
                    {
                        if (node is XElement entry && (string?) entry.Attribute("SoundName") == soundName)
                        {
                            playlist.Add(new XElement(entry));
                        }
                        else if (node is XComment comment && (string?) ReadDisabledEntry(comment)?.Attribute("SoundName") == soundName)
                        {
                            playlist.Add(new XComment(comment.Value));
                        }
                    }
                }
            }
            else
            {
                var copy = new XElement(sample);
                NormalizeBreakdownSchema(copy, usesTrackBreakDown);
                TrackList.Add(copy);
                SetEnabled(soundName, reference.IsEnabled(soundName));
            }
        }
    }
}
