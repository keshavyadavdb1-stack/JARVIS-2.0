using System.Text.Json;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Tasks;
using JARVIS.Understanding;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// Links a clause such as "minimize it" to what an earlier step of the same command produced.
/// What a step produced is read from its recorded output; the argument a reference fills is found by the
/// ordinary command rules. The link itself is the plan's existing <see cref="StepInputBinding"/>.
/// </summary>
internal static class StepReferences
{
    /// <summary>
    /// Something an earlier step opened, created, found or acted on. <see cref="Argument"/> is the argument
    /// it fills when the kind alone does not say (a window command takes a process name or a title).
    /// Neither an output path nor a literal means the step was about such a thing but cannot identify it.
    /// </summary>
    internal sealed record Entity(int Step, ReferredEntity Kind, string? OutputPath, string? Argument = null,
        string? Literal = null, int Count = 1)
    {
        public string StepId => $"step-{Step}";
    }

    /// <summary>What a reference was resolved to: a binding, a fixed value, or neither (ask).</summary>
    internal sealed record Resolution(StepInputBinding? Binding, string? Argument, string? Literal, Entity? Entity);

    public static bool IsWindowCommand(CapabilityId id) =>
        id == CapabilityId.FocusWindow || id == CapabilityId.MinimizeWindow || id == CapabilityId.MaximizeWindow ||
        id == CapabilityId.RestoreWindow || id == CapabilityId.CloseWindow;

    /// <summary>The argument the reference filled, with the kinds it accepts; null when it filled none.</summary>
    public static (string Argument, ReferredEntity[] Kinds)? ReferenceArgument(CapabilityId capability,
        IReadOnlyDictionary<string, object>? arguments)
    {
        var filled = arguments?.Where(argument => SegmentReference.IsPlaceholder(argument.Value)).ToArray();
        return filled is [var only] && AcceptedKinds(capability, only.Key) is { Length: > 0 } kinds
            ? (only.Key, kinds) : null;
    }

    /// <summary>
    /// The first argument that is still only a referring word ("it"), with the kinds it accepts; also the
    /// empty target of a command that cannot fall back to the window in front ("focus", "close window").
    /// </summary>
    public static (string Argument, ReferredEntity[] Kinds)? UnresolvedArgument(CapabilityId capability,
        IReadOnlyDictionary<string, object>? arguments)
    {
        var needsTarget = capability == CapabilityId.FocusWindow || capability == CapabilityId.RestoreWindow ||
            capability == CapabilityId.CloseWindow;
        foreach (var (name, value) in arguments ?? new Dictionary<string, object>())
            if ((SegmentReference.IsUnresolved(value) || needsTarget && arguments!.Count == 1 && value is "") && AcceptedKinds(capability, name) is { Length: > 0 } kinds)
                return (name, kinds);
        return null;
    }

    private static ReferredEntity[] AcceptedKinds(CapabilityId capability, string argument) =>
        argument.ToLowerInvariant() switch
        {
            "windowpattern" => [ReferredEntity.Application],
            "processname" when capability == CapabilityId.TerminateProcess => [ReferredEntity.Application],
            "appidentifier" => [ReferredEntity.Application, ReferredEntity.File, ReferredEntity.Folder],
            "sourcepath" or "oldpath" or "source" => [ReferredEntity.File, ReferredEntity.Folder],
            "destinationpath" or "destination" or "searchpath" => [ReferredEntity.Folder],
            "path" when capability == CapabilityId.DeleteFolder => [ReferredEntity.Folder],
            "path" when capability == CapabilityId.GetFileInfo => [ReferredEntity.File, ReferredEntity.Folder],
            "path" when capability == CapabilityId.OpenFile || capability == CapabilityId.ReadFileContent ||
                        capability == CapabilityId.DeleteFile => [ReferredEntity.File],
            _ => []
        };

    /// <summary>What a completed step leaves for later steps to refer to.</summary>
    public static IEnumerable<Entity> Produced(int step, CapabilityId capability,
        IReadOnlyDictionary<string, object> arguments, IReadOnlyDictionary<string, object> outputs)
    {
        string? Text(string path) =>
            TaskOutputBindings.TrySelect(outputs, new StepInputBinding(path, $"step-{step}", path), out var value) &&
            value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

        Entity At(ReferredEntity kind, string path, string? argument = null) =>
            new(step, kind, Text(path) is null ? null : path, argument);

        if (capability == CapabilityId.LaunchApplication)
        {
            switch (Text("type"))
            {
                case "folder": return [At(ReferredEntity.Folder, "target")];
                case "file": return [At(ReferredEntity.File, "target"), Document(step, Text("target"))];
            }
            // "notepad.exe" names a process. "ms-settings:" does not; the app's own name is its window title.
            var target = Text("target");
            return target is null ? [At(ReferredEntity.Application, "target")]
                : target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? [At(ReferredEntity.Application, "target", "processName")]
                : target.EndsWith(':') ? [At(ReferredEntity.Application, "appIdentifier", "windowPattern")]
                : [At(ReferredEntity.Application, "target", "windowPattern")];
        }
        if (IsWindowCommand(capability))
            return [At(ReferredEntity.Application, "windowTitle", "windowPattern") with
            {
                Literal = (arguments.GetValueOrDefault("processName") ?? arguments.GetValueOrDefault("windowPattern"))?.ToString()
            }];
        if (capability == CapabilityId.OpenFile)
            return [At(ReferredEntity.File, "path"), Document(step, Text("path"))];
        if (capability == CapabilityId.CreateFile || capability == CapabilityId.ReadFileContent)
            return [At(ReferredEntity.File, "path")];
        if (capability == CapabilityId.GetFileInfo)
            return [At(FileOrFolder(Text("type")), "path")];
        if (capability == CapabilityId.CreateFolder)
            return [At(ReferredEntity.Folder, "path")];
        if (capability == CapabilityId.CopyFile)
            return [At(FileOrFolder(Text("type")), "destinationPath")];
        if (capability == CapabilityId.RenameFile)
            return [At(FileOrFolder(Text("type")), "newPath")];
        if (capability == CapabilityId.MoveFile)
            return [At(ReferredEntity.File, "destination")];
        if (capability == CapabilityId.TakeScreenshot)
            return [At(ReferredEntity.File, "savedTo")];
        if (capability == CapabilityId.IntelligentSystemControl && Text("action") == "opened_folder")
            return [At(ReferredEntity.Folder, "path")];
        if (capability == CapabilityId.SearchFiles)
        {
            // One match is "it"; several are not, and picking one would be a guess.
            var found = TaskOutputBindings.TrySelect(outputs, new StepInputBinding("files", $"step-{step}", "Files"), out var files) &&
                files.ValueKind == JsonValueKind.Array ? files.EnumerateArray().Select(file => file.GetString()).ToArray() : [];
            return [new Entity(step, ReferredEntity.File, null,
                Literal: found is [{ Length: > 0 } only] ? only : null, Count: found.Length)];
        }
        // These put a browser window on screen without saying which one.
        if (capability == CapabilityId.NavigateBrowser || capability == CapabilityId.OpenUrl ||
            capability == CapabilityId.SearchYouTube || capability == CapabilityId.WebSearch)
            return [new Entity(step, ReferredEntity.Application, null)];
        return [];
    }

    private static ReferredEntity FileOrFolder(string? type) =>
        type == "directory" ? ReferredEntity.Folder : ReferredEntity.File;

    /// <summary>The window showing an opened document has the file's name in its title.</summary>
    private static Entity Document(int step, string? path) =>
        new(step, ReferredEntity.Application, null, "windowPattern",
            path is null ? null : Path.GetFileNameWithoutExtension(path));

    /// <summary>
    /// The most recent thing of a kind the argument accepts. Nothing of another kind is ever used: after
    /// "create a folder", "minimize it" has no window to act on, whatever was opened in an earlier turn.
    /// </summary>
    public static Resolution Resolve(SegmentReference reference, string argument, ReferredEntity[] kinds,
        IReadOnlyList<Entity> entities)
    {
        if (reference.Entity != ReferredEntity.Any)
            kinds = kinds.Where(kind => kind == reference.Entity).ToArray();
        var candidates = entities.Where(entity => kinds.Contains(entity.Kind)).ToArray();
        if (candidates.Length == 0) return new(null, null, null, null);

        var entity = candidates[^1];
        // "close them" after opening two things: more than one target, one argument.
        if (reference.Plural && candidates.Select(candidate => candidate.Step).Distinct().Count() > 1)
            return new(null, null, null, entity with { Count = candidates.Length });

        var isWindow = argument.Equals("windowPattern", StringComparison.OrdinalIgnoreCase);
        var target = isWindow ? entity.Argument ?? argument : argument;
        // Opening or ending an app takes the name it was addressed by, not a window title.
        if (entity.Kind == ReferredEntity.Application && !isWindow && entity.OutputPath == "windowTitle")
            return new(null, argument, entity.Literal, entity);
        return entity.OutputPath is { } output
            ? new(new StepInputBinding(target, entity.StepId, output), target, null, entity)
            : new(null, target, entity.Literal, entity);
    }

    /// <summary>The question to ask when a reference has no certain target.</summary>
    public static string Question(string clause, ReferredEntity[] kinds, Entity? entity = null)
    {
        var what = kinds.FirstOrDefault() switch
        {
            ReferredEntity.Application => "app or window",
            ReferredEntity.File => "file",
            ReferredEntity.Folder => "folder",
            _ => "item"
        };
        return entity switch
        {
            { Kind: ReferredEntity.File, Count: 0 } => $"I skipped \"{clause}\" because no file was found.",
            { Count: > 1 } => $"There is more than one {what} that could be. Which do you mean in \"{clause}\"?",
            _ => $"Which {what} do you mean in \"{clause}\"?"
        };
    }
}
