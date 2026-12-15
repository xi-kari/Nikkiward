using System.Text.Json;

namespace Nikkiward.Features.Automation;

/// <summary>One of the task lists ("配置") the user set up inside MaaNikki.</summary>
internal sealed record MaaNikkiInstance(string Name, int EnabledTasks, int TotalTasks, bool Runnable);

internal sealed record MaaNikkiSnapshot(
    string? Version,
    IReadOnlyList<MaaNikkiInstance> Instances,
    bool WebEnabled,
    int WebPort,
    string? Problem)
{
    internal bool CanRun(string? instance) =>
        instance is not null && Instances.Any(item => item.Runnable && item.Name == instance);
}

/// <summary>
/// Reads what an unpacked MaaNikki folder says about itself. Nothing here writes to that folder:
/// tasks, options and key bindings stay MaaNikki's to edit.
/// </summary>
internal static class MaaNikkiInstall
{
    internal const string ExecutableName = "MaaNikki.exe";
    internal const string ProjectName = "MaaNikki";
    internal const int DefaultWebPort = 12701;
    private const int MaxDocumentBytes = 32 * 1024 * 1024;
    private const int MaxInstances = 200;

    private static readonly JsonDocumentOptions Lenient = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>True when the folder's interface.json names the MaaNikki project.</summary>
    internal static bool TryIdentify(string directory, out string? version)
    {
        version = null;
        using var document = ReadDocument(Path.Combine(directory, "interface.json"));
        if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root ||
            Text(root, "name") != ProjectName) return false;
        version = Text(root, "version");
        return true;
    }

    internal static MaaNikkiSnapshot Read(string directory)
    {
        if (!TryIdentify(directory, out var version))
            return new(null, [], true, DefaultWebPort, "这个文件夹里读不到 MaaNikki 的 interface.json。");

        var path = Path.Combine(directory, "config", "mxu-" + ProjectName + ".json");
        if (!File.Exists(path))
            return new(version, [], true, DefaultWebPort, "还没有配置。先打开 MaaNikki 完成首次设置，并保存一套任务。");

        using var document = ReadDocument(path);
        if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root)
            return new(version, [], true, DefaultWebPort, "MaaNikki 的配置文件暂时读不出来，稍后会再读。");

        var settings = root.TryGetProperty("settings", out var value) && value.ValueKind == JsonValueKind.Object
            ? value : default;
        var webEnabled = !(settings.ValueKind == JsonValueKind.Object &&
            settings.TryGetProperty("webServerEnabled", out var enabled) && enabled.ValueKind == JsonValueKind.False);
        var webPort = settings.ValueKind == JsonValueKind.Object &&
            settings.TryGetProperty("webServerPort", out var port) && port.ValueKind == JsonValueKind.Number &&
            port.TryGetInt32(out var number) && number is > 0 and <= ushort.MaxValue ? number : DefaultWebPort;

        var names = new List<(string Name, int Enabled, int Total)>();
        if (root.TryGetProperty("instances", out var instances) && instances.ValueKind == JsonValueKind.Array)
        {
            foreach (var instance in instances.EnumerateArray().Take(MaxInstances))
            {
                if (instance.ValueKind != JsonValueKind.Object || Text(instance, "name") is not { } name) continue;
                int total = 0, on = 0;
                if (instance.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
                {
                    foreach (var task in tasks.EnumerateArray())
                    {
                        total++;
                        if (task.ValueKind == JsonValueKind.Object && task.TryGetProperty("enabled", out var flag) &&
                            flag.ValueKind == JsonValueKind.True) on++;
                    }
                }
                names.Add((name, on, total));
            }
        }

        // MaaNikki refuses --instance when the name is missing or shared by two task lists.
        var shared = names.GroupBy(item => item.Name).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        var list = names.Select(item => new MaaNikkiInstance(item.Name, item.Enabled, item.Total,
            RunnableName(item.Name) && !shared.Contains(item.Name))).ToArray();
        return new(version, list, webEnabled, webPort,
            list.Length == 0 ? "MaaNikki 里还没有任务配置。先在 MaaNikki 里添加任务。" : null);
    }

    /// <summary>MaaNikki's own switches: run one named task list once, optionally quitting afterwards.</summary>
    internal static string[] RunArguments(string instance, bool quitAfterRun)
    {
        if (!RunnableName(instance)) throw new InvalidDataException("配置名称不能用于启动参数。");
        return quitAfterRun
            ? ["--autostart", "--instance=" + instance, "--quit-after-run"]
            : ["--autostart", "--instance=" + instance];
    }

    private static bool RunnableName(string name) =>
        name.Length is > 0 and <= 200 && !name.Any(char.IsControl);

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // MaaNikki replaces its files atomically while it runs, so a read that loses the race simply reports nothing.
    // The file belongs to another program: no more than the limit is ever read, however it grows meanwhile.
    private static JsonDocument? ReadDocument(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
            if (stream.Length > MaxDocumentBytes) return null;
            var content = new byte[(int)stream.Length];
            var text = content.AsMemory(0, stream.ReadAtLeast(content, content.Length, throwOnEndOfStream: false));
            if (text.Span.StartsWith("﻿"u8)) text = text[3..];
            return JsonDocument.Parse(text, Lenient);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }
}
