using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using FH6RB.Assets;
using FH6RB.Services;

namespace FH6RB.ViewModels;

public sealed class BackupRow : ObservableObject
{
    public required BackupEntry Entry { get; init; }
    public bool CanRestore { get; init; }
    public bool CanRestoreNow => CanRestore && Tools.CanBuild;
    public string RestoreTip => Tools.CanBuild ? Str.BtnRestore
        : string.Format(Str.TipMissingToolsFmt, string.Join(", ", Tools.MissingForBuild()));

    public void RefreshToolAvailability()
    {
        OnPropertyChanged(nameof(CanRestoreNow));
        OnPropertyChanged(nameof(RestoreTip));
    }

    public string Name => Entry.Manifest.Name;

    public string CreatedLocal =>
        DateTime.TryParse(Entry.Manifest.CreatedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
            ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : Entry.Manifest.CreatedUtc;

    public string Info => string.Format(Str.BackupInfoFmt,
        Entry.Manifest.GameLabel, Entry.Manifest.StationNumber, Entry.Manifest.StationName);

    public string Meta => string.Format(Str.BackupMetaFmt,
        Entry.Manifest.TrackCount, Entry.Manifest.CustomCount, BankCount, CreatedLocal);

    public int BankCount => Entry.Manifest.Variants.Count > 0
        ? Entry.Manifest.Variants.Count
        : string.IsNullOrEmpty(Entry.Manifest.BankName) ? 0 : 1;
}

public sealed partial class BackupsViewModel : ObservableObject
{
    private readonly StationInfo? _station;
    private readonly HashSet<int>? _availableStations;

    public string GamePath { get; }

    public ObservableCollection<BackupRow> Items { get; } = [];

    public bool HasItems => Items.Count > 0;

    public BackupsViewModel(string gamePath, StationInfo? station, IEnumerable<StationInfo>? availableStations = null)
    {
        GamePath = gamePath;
        _station = station;
        _availableStations = availableStations?.Select(s => s.Number).ToHashSet();
        Refresh();
    }

    public void RefreshToolAvailability()
    {
        foreach (var row in Items) row.RefreshToolAvailability();
    }

    public void Refresh()
    {
        Items.Clear();

        var entries = StationBackupService.List();
        var resources = entries.Count == 0 || !Directory.Exists(GamePath) || (_station is null && GameScanner.FindExe(GamePath) is null)
            ? null : GameScanner.ReadRadioResources(GamePath);
        var label = resources is null ? "" : StationBackupService.GameLabel(GamePath, resources);
        foreach (var e in entries)
        {
            var can = resources is not null && (_station?.Number == e.Manifest.StationNumber
                || _availableStations?.Contains(e.Manifest.StationNumber) == false) && StationBackupService.Matches(e.Manifest, label, resources);
            Items.Add(new BackupRow { Entry = e, CanRestore = can });
        }

        OnPropertyChanged(nameof(HasItems));
    }
}
