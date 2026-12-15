using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Nikkiward.Serialization;
using Nikkiward.Services;

namespace Nikkiward.Features.Automation;

internal enum AutomationTool
{
    MaaNikki,
    Whimbox,
}

internal enum AutomationToolStatus
{
    NotLinked,
    Missing,
    Changed,
    Ready,
}

internal sealed record AutomationToolRegistration
{
    public required string ExecutablePath { get; init; }

    public required string Sha256 { get; init; }

    public string? Version { get; init; }

    public DateTimeOffset RegisteredAtUtc { get; init; }
}

/// <summary>
/// Everything Nikkiward remembers about automation: that the user accepted the notice,
/// which third-party programs they pointed it at, and the last MaaNikki run choice.
/// </summary>
internal sealed record AutomationDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public DateTimeOffset? AcknowledgedAtUtc { get; init; }

    public AutomationToolRegistration? MaaNikki { get; init; }

    public AutomationToolRegistration? Whimbox { get; init; }

    public string? MaaNikkiInstance { get; init; }

    public bool MaaNikkiQuitAfterRun { get; init; }

    [JsonIgnore]
    public bool Acknowledged => AcknowledgedAtUtc is not null;

    internal AutomationToolRegistration? Registration(AutomationTool tool) =>
        tool == AutomationTool.MaaNikki ? MaaNikki : Whimbox;

    internal AutomationDocument With(AutomationTool tool, AutomationToolRegistration? registration) =>
        tool == AutomationTool.MaaNikki ? this with { MaaNikki = registration } : this with { Whimbox = registration };
}

internal sealed record AutomationToolState(AutomationToolStatus Status, string? ExecutablePath, string? Version)
{
    internal static readonly AutomationToolState NotLinked = new(AutomationToolStatus.NotLinked, null, null);

    internal bool IsReady => Status == AutomationToolStatus.Ready;

    internal string? Directory => ExecutablePath is null ? null : Path.GetDirectoryName(ExecutablePath);
}

internal sealed class AutomationException(string message) : Exception(message);

internal static class AutomationToolRules
{
    internal static string ExecutableName(AutomationTool tool) =>
        tool == AutomationTool.MaaNikki ? MaaNikkiInstall.ExecutableName : "whimbox_app.exe";

    /// <summary>The project's own site, where the user gets the program. Nikkiward opens it and downloads nothing itself.</summary>
    internal static Uri Homepage(AutomationTool tool) => new(tool == AutomationTool.MaaNikki
        ? "https://maanikki.cn/"
        : "https://nikkigallery.vip/whimbox/");

    internal static AutomationTool Parse(string value) => value switch
    {
        "maanikki" => AutomationTool.MaaNikki,
        "whimbox" => AutomationTool.Whimbox,
        _ => throw new InvalidDataException("未知的自动化工具。"),
    };

    internal static string Validate(AutomationTool tool, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("没有选择程序。");
        var fullPath = Path.GetFullPath(path.Trim().Trim('"'));
        if (!string.Equals(Path.GetFileName(fullPath), ExecutableName(tool), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"请选择 {ExecutableName(tool)}。");
        if (!File.Exists(fullPath)) throw new FileNotFoundException($"找不到 {ExecutableName(tool)}。", fullPath);
        RequirePlainFile(fullPath);
        if (tool == AutomationTool.MaaNikki && !MaaNikkiInstall.TryIdentify(Path.GetDirectoryName(fullPath)!, out _))
            throw new InvalidDataException("这个文件夹里没有 MaaNikki 的 interface.json。请选择完整解压后的 MaaNikki 文件夹里的 MaaNikki.exe。");
        return fullPath;
    }

    internal static void RequirePlainFile(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("程序文件不能是链接。");
    }

    internal static string? ReadVersion(AutomationTool tool, string executablePath)
    {
        if (tool == AutomationTool.MaaNikki)
            return MaaNikkiInstall.TryIdentify(Path.GetDirectoryName(executablePath)!, out var version) ? version : null;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(executablePath);
            var value = string.IsNullOrWhiteSpace(info.ProductVersion) ? info.FileVersion : info.ProductVersion;
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}

internal sealed class AutomationToolRegistry
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonTypeInfo<AutomationDocument> DocumentJson =
        new NikkiwardJsonContext(SerializerOptions).AutomationDocument;

    private const long MaxDocumentBytes = 1024 * 1024;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<string, (long Length, DateTime WriteUtc, string Hash)> _hashes = new(StringComparer.OrdinalIgnoreCase);

    internal AutomationToolRegistry(string? applicationRoot = null) =>
        DocumentPath = Path.Combine(
            applicationRoot is null ? ApplicationDataPaths.Root : Path.GetFullPath(applicationRoot),
            "ExternalTools",
            "automation.json");

    internal string DocumentPath { get; }

    /// <summary>A missing or unreadable record reads as "nothing enabled, nothing linked".</summary>
    internal AutomationDocument Load()
    {
        try
        {
            var file = new FileInfo(DocumentPath);
            if (!file.Exists || file.Length > MaxDocumentBytes) return new();
            var document = JsonSerializer.Deserialize(File.ReadAllText(DocumentPath), DocumentJson);
            return document is { SchemaVersion: AutomationDocument.CurrentSchemaVersion } &&
                   Usable(document.MaaNikki) && Usable(document.Whimbox) ? document : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new();
        }

        static bool Usable(AutomationToolRegistration? registration) => registration is null ||
            (Path.IsPathFullyQualified(registration.ExecutablePath ?? "") &&
             registration.Sha256 is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit));
    }

    internal Task<AutomationDocument> AcknowledgeAsync(CancellationToken cancellationToken = default) =>
        UpdateAsync(document => document.Acknowledged ? document : document with { AcknowledgedAtUtc = DateTimeOffset.UtcNow },
            cancellationToken);

    internal async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            File.Delete(DocumentPath);
            lock (_hashes) _hashes.Clear();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    internal async Task<AutomationDocument> RegisterAsync(
        AutomationTool tool,
        string executablePath,
        CancellationToken cancellationToken = default)
    {
        var fullPath = AutomationToolRules.Validate(tool, executablePath);
        lock (_hashes) _hashes.Remove(fullPath);
        var registration = new AutomationToolRegistration
        {
            ExecutablePath = fullPath,
            Sha256 = await Task.Run(() => Hash(fullPath), cancellationToken),
            Version = AutomationToolRules.ReadVersion(tool, fullPath),
            RegisteredAtUtc = DateTimeOffset.UtcNow,
        };
        return await UpdateAsync(document => document.With(tool, registration), cancellationToken);
    }

    internal Task<AutomationDocument> UnregisterAsync(AutomationTool tool, CancellationToken cancellationToken = default) =>
        UpdateAsync(document => document.With(tool, null), cancellationToken);

    internal Task<AutomationDocument> SaveMaaNikkiChoiceAsync(
        string? instance,
        bool quitAfterRun,
        CancellationToken cancellationToken = default) =>
        UpdateAsync(document => document with { MaaNikkiInstance = instance, MaaNikkiQuitAfterRun = quitAfterRun },
            cancellationToken);

    /// <summary>
    /// Whether the program is still the file the user confirmed. Both tools update themselves, so a
    /// changed file is reported for the user to confirm again instead of being started silently.
    /// This is a notice of change, not a seal: the scripts and libraries beside the program are not covered.
    /// </summary>
    internal async Task<AutomationToolState> InspectAsync(
        AutomationDocument document,
        AutomationTool tool,
        CancellationToken cancellationToken = default)
    {
        if (document.Registration(tool) is not { } registration) return AutomationToolState.NotLinked;
        var path = registration.ExecutablePath;
        try
        {
            if (!File.Exists(path)) return new(AutomationToolStatus.Missing, path, registration.Version);
            AutomationToolRules.RequirePlainFile(path);
            var hash = await Task.Run(() => Hash(path), cancellationToken);
            return new(string.Equals(hash, registration.Sha256, StringComparison.OrdinalIgnoreCase)
                ? AutomationToolStatus.Ready : AutomationToolStatus.Changed, path, registration.Version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Unreadable right now, for instance in the middle of the tool's own update.
            return new(AutomationToolStatus.Changed, path, registration.Version);
        }
    }

    /// <summary>Whether another path holds the very content confirmed for this registration.</summary>
    internal bool HasConfirmedContent(AutomationToolRegistration registration, string path)
    {
        try
        {
            return string.Equals(Hash(path), registration.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<AutomationDocument> UpdateAsync(
        Func<AutomationDocument, AutomationDocument> change,
        CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            var current = Load();
            var next = change(current);
            if (next == current) return current;
            var directory = Path.GetDirectoryName(DocumentPath)!;
            Directory.CreateDirectory(directory);
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("外部工具登记目录不能是链接。");
            using var file = new AtomicFile(DocumentPath);
            await JsonSerializer.SerializeAsync(file.Stream, next, DocumentJson, cancellationToken);
            file.Commit(overwrite: true, cancellationToken);
            return next;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // The page polls while it is open, and the Whimbox desktop program is well over a hundred megabytes, so an
    // unchanged size and write time keep the previous digest. Both are read from the handle that is hashed, before
    // and after, and a file that moved underneath is not remembered. Nobody is locked out: a tool updating itself
    // must not fail because the launcher was looking.
    private string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
        var stamp = (stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle));
        lock (_hashes)
        {
            if (_hashes.TryGetValue(path, out var known) && (known.Length, known.WriteUtc) == stamp) return known.Hash;
        }

        var hash = Convert.ToHexString(SHA256.HashData(stream));
        if ((stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle)) == stamp)
            lock (_hashes) _hashes[path] = (stamp.Length, stamp.Item2, hash);
        return hash;
    }

    /// <summary>Hashes the file again right before it is started, whatever an earlier look remembered.</summary>
    internal Task<AutomationToolState> VerifyForLaunchAsync(
        AutomationDocument document,
        AutomationTool tool,
        CancellationToken cancellationToken = default)
    {
        if (document.Registration(tool) is { } registration)
            lock (_hashes) _hashes.Remove(registration.ExecutablePath);
        return InspectAsync(document, tool, cancellationToken);
    }
}
