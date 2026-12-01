using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FH6RB.Core;

namespace FH6RB.Services;

internal sealed class GameFileTransaction : IDisposable
{
    private sealed record Change(string Target, bool Existed, bool Delete = false);
    private sealed record Journal(Guid Id, bool Settled, Change[] Changes, bool Preparing = false);

    private const string JournalName = ".fhre-transaction.json";
    private static readonly JsonSerializerOptions JournalOptions = new() { RespectRequiredConstructorParameters = true };
    private readonly Guid _id = Guid.NewGuid();
    private string _root;
    private string JournalPath => Path.Combine(_root, JournalName);
    private readonly List<Change> _changes = [];
    private readonly Dictionary<string, byte[]> _radioHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BankFileStamp> _bankStamps = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileStream> _locks = [];
    private bool _journalOwnsStaging;

    public GameFileTransaction(string gamePath) : this(gamePath, GameScanner.InstallationRoot(Path.GetFullPath(gamePath)), true)
    {
    }

    private GameFileTransaction(string gamePath, string installation, bool acquireLock)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gamePath));
        EnsureUnlinkedPath(JournalPath);
        if (!acquireLock) return;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(installation).ToUpperInvariant())));
        var locks = Path.Combine(AppPaths.TempBase, "game-locks");
        Directory.CreateDirectory(locks);
        _locks.Add(OpenLock(Path.Combine(locks, digest + ".lock")));
        try
        {
            foreach (var folder in new[] { installation, GameScanner.MediaRoot(installation, false), GameScanner.MediaRoot(installation, true) }
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.Equals(folder, _root, StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(folder, JournalName))) continue;
                using var pending = new GameFileTransaction(folder, installation, false);
                pending.Recover();
            }
            Recover();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static bool RecoverPending(string gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || !File.Exists(Path.Combine(gamePath, JournalName))) return false;
        using var transaction = new GameFileTransaction(gamePath);
        return true;
    }

    public void LimitToOverlay()
    {
        if (_changes.Count != 0) throw new InvalidOperationException("Cannot change the target folder after staging files.");
        _root = GameScanner.MediaRoot(_root, true);
        EnsureUnlinkedPath(JournalPath);
    }

    private static FileStream OpenLock(string path) => new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
        FileShare.None, 1, FileOptions.DeleteOnClose);

    public string Stage(string path) => Register(path, false);

    public void Delete(string path) => Register(path, true);

    private string Register(string path, bool delete)
    {
        var target = TargetPath(path);
        if (_changes.Any(change => string.Equals(change.Target, target, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"File already staged: {target}");

        var staged = StagePath(target, _id);
        EnsureUnlinkedPath(staged);
        EnsureUnlinkedPath(staged + ".tmp");
        var lockPath = target + ".fhre-lock";
        EnsureUnlinkedPath(lockPath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        _locks.Add(OpenLock(lockPath));
        var exists = File.Exists(target);
        if (delete && !exists) throw new FileNotFoundException("File to restore is missing.", target);
        _changes.Add(new Change(target, exists, delete));
        WriteJournal(new Journal(_id, false, _changes.ToArray(), Preparing: true));
        return staged;
    }

    public void EnsureGameClosed()
    {
        if (GameScanner.IsGameProcessRunning(GameScanner.InstallationRoot(_root)))
            throw new IOException("Close the game before writing its radio files.");
    }

    public void CleanRestoredBackup(string path, Action<string>? retained)
    {
        try
        {
            if (!path.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Expected a restored backup.");
            var target = TargetPath(path);
            if (_radioHashes.TryGetValue(target, out var hash)) VerifyRadio(target, target, hash);
            else
            {
                using var input = File.OpenRead(target);
                if (BankFileStamp.Read(input) != _bankStamps[target]) throw new IOException("The backup changed.");
            }
            File.Delete(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Line($"restored backup retained: {path}: {ex.Message}");
            retained?.Invoke(path);
        }
    }

    public void Commit() => CommitAfter(null);

    public void CommitAfter(Action? beforeCommit)
    {
        FileGuard.EnsureWritable(_changes.Select(change => change.Target));
        beforeCommit?.Invoke();
        foreach (var (path, stamp) in _bankStamps)
        {
            using var input = File.OpenRead(path);
            if (BankFileStamp.Read(input) != stamp) throw new IOException(Assets.Str.StatusBuildBankChanged);
        }
        foreach (var (path, hash) in _radioHashes) VerifyRadio(path, path, hash);
        if (_changes.Count == 0) return;
        var changes = _changes.ToArray();
        foreach (var change in changes)
        {
            var staged = StagePath(change.Target, _id);
            EnsureSafeChangePaths(change, _id);
            if (!change.Delete && !File.Exists(staged)) throw new FileNotFoundException("Staged game file is missing.", staged);
        }

        var journal = new Journal(_id, false, changes);
        EnsureGameClosed();
        WriteJournal(journal);
        _journalOwnsStaging = true;
        try
        {
            foreach (var change in changes)
            {
                var staged = StagePath(change.Target, _id);
                if (change.Existed)
                {
                    var rollback = RollbackPath(change.Target, _id);
                    if (change.Delete) File.Move(change.Target, rollback);
                    else File.Replace(staged, change.Target, rollback);
                    if (_radioHashes.TryGetValue(change.Target, out var hash)) VerifyRadio(rollback, change.Target, hash);
                }
                else File.Move(staged, change.Target);
            }
            WriteJournal(journal with { Settled = true });
        }
        catch (Exception error)
        {
            try { Recover(journal); }
            catch (Exception recoveryError)
            {
                throw new IOException($"Could not roll back the game files. Recovery journal: {JournalPath}",
                    new AggregateException(error, recoveryError));
            }
            throw;
        }
        Cleanup(journal);
        if (File.Exists(JournalPath)) throw new IOException($"Radio files were committed. Cleanup is pending: {JournalPath}");
    }

    private void Recover()
    {
        if (!File.Exists(JournalPath)) return;
        Journal? journal;
        using (var stream = File.OpenRead(JournalPath)) journal = JsonSerializer.Deserialize<Journal>(stream, JournalOptions);
        if (journal is null || journal.Id == Guid.Empty || journal.Changes is not { Length: > 0 })
            throw new InvalidDataException($"Invalid game file recovery journal: {JournalPath}");

        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in journal.Changes)
        {
            if (change is null || string.IsNullOrEmpty(change.Target)
                || !string.Equals(change.Target, TargetPath(change.Target), StringComparison.OrdinalIgnoreCase)
                || !targets.Add(change.Target))
                throw new InvalidDataException($"Invalid target in game file recovery journal: {JournalPath}");
        }
        if (!journal.Preparing && !journal.Settled && GameScanner.IsGameProcessRunning(GameScanner.InstallationRoot(_root)))
            throw new IOException("Close the game before recovering its radio files.");

        Recover(journal);
        if (File.Exists(JournalPath)) throw new IOException($"Could not remove the recovery journal: {JournalPath}");
    }

    private void Recover(Journal journal)
    {
        if (!journal.Preparing && !journal.Settled)
        {
            foreach (var change in journal.Changes) EnsureSafeChangePaths(change, journal.Id);
            foreach (var change in journal.Changes.Reverse())
            {
                var rollback = RollbackPath(change.Target, journal.Id);
                if (File.Exists(rollback)) File.Move(rollback, change.Target, overwrite: true);
                else if (!change.Existed && !File.Exists(StagePath(change.Target, journal.Id))) File.Delete(change.Target);
                else if (change.Existed && !File.Exists(change.Target))
                    throw new IOException($"Original file is missing: {change.Target}");
            }
            WriteJournal(journal with { Settled = true });
            Log.Line($"Recovered interrupted game file transaction: {_root}");
        }
        Cleanup(journal);
    }

    private void WriteJournal(Journal journal)
    {
        EnsureUnlinkedPath(JournalPath);
        Atomic.Write(JournalPath, stream => JsonSerializer.Serialize(stream, journal, JournalOptions), uniqueTemporary: true);
    }

    private void Cleanup(Journal journal)
    {
        var clean = true;
        foreach (var change in journal.Changes)
        {
            var staged = StagePath(change.Target, journal.Id);
            clean &= DeleteTemporary(staged);
            clean &= DeleteTemporary(staged + ".tmp");
            clean &= DeleteTemporary(RollbackPath(change.Target, journal.Id));
        }
        if (clean) DeleteTemporary(JournalPath);
    }

    private string TargetPath(string path)
    {
        var target = Path.GetFullPath(path);
        var prefix = Path.EndsInDirectorySeparator(_root) ? _root : _root + Path.DirectorySeparatorChar;
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !GameScanner.IsRadioFile(target))
            throw new IOException($"Invalid game radio file target: {target}");
        EnsureUnlinkedPath(target);
        return target;
    }

    private void EnsureSafeChangePaths(Change change, Guid id)
    {
        EnsureUnlinkedPath(change.Target);
        EnsureUnlinkedPath(StagePath(change.Target, id));
        EnsureUnlinkedPath(RollbackPath(change.Target, id));
    }

    internal static void EnsureUnlinkedPath(string path)
    {
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException($"Game radio files cannot be written through a link: {path}");

        for (var folder = Path.GetDirectoryName(path); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (new DirectoryInfo(folder).LinkTarget is not null)
                throw new IOException($"Game radio files cannot be written through a linked folder: {folder}");
        }
    }

    private static string StagePath(string target, Guid id) => $"{target}.{id:N}.stage";

    private static string RollbackPath(string target, Guid id) => $"{target}.{id:N}.rollback";

    public FileStream HoldBankForReading(string path)
    {
        var input = File.OpenRead(path);
        _locks.Add(input);
        return input;
    }

    public void ExpectBank(string path)
    {
        if (_bankStamps.ContainsKey(path)) return;
        using var input = File.OpenRead(path);
        _bankStamps.Add(path, BankFileStamp.Read(input));
    }

    public void ExpectRadio(string path, RadioInfo radio) => _radioHashes.TryAdd(Path.GetFullPath(path), radio.SourceHash);

    private static void VerifyRadio(string path, string target, byte[] expected)
    {
        using var stream = File.OpenRead(path);
        if (!SHA256.HashData(stream).AsSpan().SequenceEqual(expected))
            throw new IOException(string.Format(Assets.Str.StatusBuildRadioChangedFmt, Path.GetFileName(target)));
    }

    public void StageRadio(RadioInfo radio, string source, string target, int stationNumber)
    {
        ExpectRadio(source, radio);
        radio.Save(Stage(target), stationNumber);
    }

    public void Dispose()
    {
        if (!_journalOwnsStaging && _changes.Count > 0)
        {
            Cleanup(new Journal(_id, false, _changes.ToArray(), Preparing: true));
        }
        foreach (var handle in _locks) handle.Dispose();
    }

    private bool DeleteTemporary(string path)
    {
        try
        {
            EnsureUnlinkedPath(path);
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Line($"game files: could not remove temporary file {path}: {ex}");
            return false;
        }
    }
}
