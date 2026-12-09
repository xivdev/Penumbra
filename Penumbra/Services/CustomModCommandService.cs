using Dalamud.Game.Command;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Shell;
using Luna;
using Penumbra.Api.Enums;
using Penumbra.Collections;
using Penumbra.Collections.Manager;
using Penumbra.Communication;
using Penumbra.GameData.Data;
using Penumbra.Interop.PathResolving;
using Penumbra.Interop.Services;
using Penumbra.Meta.Manipulations;
using Penumbra.Mods;
using Penumbra.Mods.Editor;
using Penumbra.Mods.Groups;
using Penumbra.Mods.Manager;
using Penumbra.Mods.Settings;
using Penumbra.String.Classes;
using Penumbra.Util;

namespace Penumbra.Services;

/// <summary> Registers commands that save a mod's enabled state, disable its conflicts, and optionally play an emote. </summary>
public sealed unsafe class CustomModCommandService : IDisposable, IScopedService
{
    private readonly IFramework           _framework;
    private readonly ICommandManager      _commands;
    private readonly IObjectTable         _objects;
    private readonly ModManager           _mods;
    private readonly CollectionManager    _collections;
    private readonly CollectionResolver   _collectionResolver;
    private readonly RedrawService        _redraw;
    private readonly CommunicatorService _communicator;
    private readonly ObjectIdentification _identifier;
    private readonly Dictionary<string, Mod>    _registered = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _issues     = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(ModCollection Collection, Mod Mod), Mod[]> _installedConflictCache = [];
    private readonly Dictionary<(ModCollection Collection, Mod Mod), PotentialModData> _potentialModDataCache = [];
    private string? _pendingEmoteCommand;
    private nint _pendingRedrawActor;
    private bool _disposed;

    public CustomModCommandService(IFramework framework, ICommandManager commands, IObjectTable objects,
        ModManager mods, CollectionManager collections, CollectionResolver collectionResolver,
        RedrawService redraw, CommunicatorService communicator, ObjectIdentification identifier)
    {
        _framework    = framework;
        _commands     = commands;
        _objects      = objects;
        _mods         = mods;
        _collections  = collections;
        _collectionResolver = collectionResolver;
        _redraw       = redraw;
        _communicator = communicator;
        _identifier   = identifier;

        _redraw.GameObjectRedrawn += OnGameObjectRedrawn;
        _communicator.ModDataChanged.Subscribe(OnModDataChanged, ModDataChanged.Priority.ModFileSystem);
        _communicator.ModSettingChanged.Subscribe(OnPotentialConflictSettingsChanged,
            ModSettingChanged.Priority.CollectionCacheManager);
        _communicator.ModOptionChanged.Subscribe(OnModOptionChanged, ModOptionChanged.Priority.CollectionStorage);
        _communicator.CollectionInheritanceChanged.Subscribe(OnPotentialConflictInheritanceChanged,
            CollectionInheritanceChanged.Priority.CollectionCacheManager);
        _communicator.ModPathChanged.Subscribe(OnModPathChanged, ModPathChanged.Priority.ModManager);
        _communicator.ModDiscoveryStarted.Subscribe(OnModDiscoveryStarted, ModDiscoveryStarted.Priority.CollectionCacheManager);
        _communicator.ModDiscoveryFinished.Subscribe(OnModDiscoveryFinished, ModDiscoveryFinished.Priority.ModCacheManager);
        identifier.Awaiter.ContinueWith(_ => QueueRebuild(), TaskScheduler.Default);
        _framework.RunOnFrameworkThread(RebuildCommands);
    }

    public string? GetStatus(Mod mod)
        => _issues.GetValueOrDefault(mod.Identifier);

    public bool HasCustomCommand(Mod mod)
        => mod.CustomCommandEnabled && IsValidCommand(NormalizeCommand(mod.CustomCommand));

    public Mod[] GetInstalledConflictMembers(Mod mod, ModCollection collection)
    {
        var key = (collection, mod);
        if (_installedConflictCache.TryGetValue(key, out var conflicts))
            return conflicts;

        var data = GetPotentialModData(mod, collection);
        conflicts = (data.Paths.Count > 0 || data.Manipulations.Count > 0)
            ? _mods.Where(other => other != mod
                && (other.TotalFileCount + other.TotalSwapCount + other.TotalManipulations > 0)
                && HasOverlappingData(data, GetPotentialModData(other, collection))).ToArray()
            : [];
        _installedConflictCache[key] = conflicts;
        return conflicts;
    }

    public bool HasInstalledConflicts(Mod mod, ModCollection collection)
        => GetInstalledConflictMembers(mod, collection).Length > 0;

    private PotentialModData GetPotentialModData(Mod mod, ModCollection collection)
    {
        var key = (collection, mod);
        if (_potentialModDataCache.TryGetValue(key, out var cached))
            return cached;

        var settings = collection.GetActualSettings(mod.Index).Settings?.DeepCopy() ?? ModSettings.DefaultSettings(mod);
        settings.Enabled = true;
        var data = ModSettings.GetResolveData(mod, settings);
        var emotes = GetSelectedEmotes(mod, settings, out _).Select(entry => entry.Emote.RowId).ToHashSet();
        cached = new PotentialModData(data.FileRedirections.Keys.ToHashSet(), data.Manipulations.Identifiers.ToHashSet(), emotes);
        _potentialModDataCache[key] = cached;
        return cached;
    }

    private static bool HasOverlappingData(PotentialModData target, PotentialModData other)
        => target.Paths.Overlaps(other.Paths)
        || target.Manipulations.Overlaps(other.Manipulations)
        || target.Emotes.Overlaps(other.Emotes);

    private void InvalidateInstalledConflictCache()
    {
        _installedConflictCache.Clear();
        _potentialModDataCache.Clear();
    }

    private void OnPotentialConflictSettingsChanged(in ModSettingChanged.Arguments _)
        => InvalidateInstalledConflictCache();

    private void OnPotentialConflictInheritanceChanged(in CollectionInheritanceChanged.Arguments _)
        => InvalidateInstalledConflictCache();

    public IdentifiedEmote[] GetCurrentEmoteCandidates(Mod mod, ModSettings settings)
    {
        var selected = GetSelectedEmotes(mod, settings, out _);
        return selected.Length > 0
            ? selected
            : mod.ChangedItems.Values.OfType<IdentifiedEmote>().DistinctBy(entry => entry.Emote.RowId).ToArray();
    }

    public bool IsCustomCommandConflictPair(Mod mod, Mod other)
        => HasCustomCommand(mod) && HasCustomCommand(other);

    private void OnModDataChanged(in ModDataChanged.Arguments arguments)
    {
        if (arguments.Type.HasFlag(ModDataChangeType.CustomCommand))
            QueueRebuild();
    }

    private void OnModOptionChanged(in ModOptionChanged.Arguments _)
    {
        InvalidateInstalledConflictCache();
        QueueRebuild();
    }

    private void OnModPathChanged(in ModPathChanged.Arguments arguments)
    {
        InvalidateInstalledConflictCache();
        if (arguments.Type is not ModPathChangeType.StartingReload)
            QueueRebuild();
    }

    private void OnModDiscoveryStarted()
        => InvalidateInstalledConflictCache();

    private void OnModDiscoveryFinished()
    {
        InvalidateInstalledConflictCache();
        QueueRebuild();
    }

    private void QueueRebuild()
    {
        if (!_disposed)
            _framework.RunOnFrameworkThread(RebuildCommands);
    }

    private void RebuildCommands()
    {
        if (_disposed)
            return;

        foreach (var command in _registered.Keys)
            _commands.RemoveHandler(command);
        _registered.Clear();
        _issues.Clear();

        var candidates = new List<(Mod Mod, string Command)>();
        foreach (var mod in _mods)
        {
            if (!mod.CustomCommandEnabled)
                continue;

            var command = NormalizeCommand(mod.CustomCommand);
            if (!IsValidCommand(command))
            {
                _issues[mod.Identifier] = "Use one slash command, such as /pose2.";
                continue;
            }

            candidates.Add((mod, command));
        }

        foreach (var group in candidates.GroupBy(candidate => candidate.Command, StringComparer.OrdinalIgnoreCase))
        {
            var entries = group.ToArray();
            if (entries.Length > 1)
            {
                foreach (var entry in entries)
                    _issues[entry.Mod.Identifier] = $"{group.Key} is assigned to more than one mod.";
                continue;
            }

            var (mod, command) = entries[0];
            if (_commands.Commands.ContainsKey(command))
            {
                _issues[mod.Identifier] = $"{command} is already registered by another plugin.";
                continue;
            }

            try
            {
                _commands.AddHandler(command, new CommandInfo((_, _) => Activate(mod, command))
                {
                    HelpMessage = $"Enable {mod.Name} and disable any installed conflicts.",
                    ShowInHelp  = false,
                });
                _registered.Add(command, mod);
            }
            catch (Exception e)
            {
                _issues[mod.Identifier] = $"Could not register {command}: {e.Message}";
                Penumbra.Log.Warning($"Could not register custom mod command {command} for {mod.Name}: {e}");
            }
        }
    }

    private static string NormalizeCommand(string command)
    {
        command = command.Trim();
        return command.StartsWith('/') ? command : $"/{command}";
    }

    private static bool IsValidCommand(string command)
    {
        if (command.Length < 2 || command[0] != '/' || !char.IsAsciiLetter(command[1]))
            return false;

        for (var i = 2; i < command.Length; ++i)
        {
            var c = command[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-')
                return false;
        }

        return true;
    }

    private void Activate(Mod registeredMod, string command)
    {
        if (!_mods.TryGetMod(registeredMod.Identifier.AsSpan(), out var mod))
            return;

        var collection = _collectionResolver.PlayerCollection();
        if (_objects.LocalPlayer is null)
            return;

        var settings = collection.GetActualSettings(mod.Index).Settings ?? ModSettings.DefaultSettings(mod);
        var nativeCommands = Array.Empty<string>();
        if (TryGetCommandEmote(mod, settings, out var emote, out var ambiguous) && emote is not null)
            nativeCommands = GetNativeEmoteCommands(emote.Emote);
        else if (ambiguous)
        {
            // A command must have one emote target before it can safely choose which competing mods to switch.
            return;
        }

        var commandEmoteId = emote?.Emote.RowId;
        var conflicts = GetCommandConflictMembers(mod, collection, commandEmoteId);
        ActivateConflictSwitch(collection, mod, conflicts, nativeCommands);
    }

    private Mod[] GetCommandConflictMembers(Mod mod, ModCollection collection, uint? commandEmoteId)
    {
        if (commandEmoteId is not { } emoteId)
            return GetInstalledConflictMembers(mod, collection);

        return _mods.Where(other => other != mod
                && (other.TotalFileCount + other.TotalSwapCount + other.TotalManipulations > 0)
                && IsScopedToEmote(other, collection, emoteId))
            .ToArray();
    }

    private bool IsScopedToEmote(Mod mod, ModCollection collection, uint emoteId)
    {
        var emotes = GetPotentialModData(mod, collection).Emotes;
        if (mod.CustomCommandEmoteId is > 0 && emotes.Contains(mod.CustomCommandEmoteId))
            return mod.CustomCommandEmoteId == emoteId;

        // A mod with one changed emote has an unambiguous scope. Multi-emote mods need
        // their own emote selection to avoid coupling unrelated command groups.
        return emotes.Count == 1 && emotes.Contains(emoteId);
    }

    private bool TryGetCommandEmote(Mod mod, ModSettings settings, out IdentifiedEmote? emote, out bool ambiguous)
    {
        emote     = null;
        ambiguous = false;
        var emotes = GetSelectedEmotes(mod, settings, out var selectedOptions);
        var availableEmotes = mod.ChangedItems.Values.OfType<IdentifiedEmote>()
            .DistinctBy(entry => entry.Emote.RowId)
            .ToArray();

        if (mod.CustomCommandEmoteId is > 0)
        {
            var candidates = emotes.Length > 0 ? emotes : availableEmotes;
            var chosen = candidates.FirstOrDefault(entry => entry.Emote.RowId == mod.CustomCommandEmoteId);
            if (chosen is not null)
                emotes = [chosen];
            else if (candidates.Length > 1)
                ambiguous = true;
        }

        if (emotes.Length is 0)
        {
            var namedMatches = availableEmotes.Where(emote => selectedOptions.Any(option
                    => ShareNameToken(option, emote.Emote.Name.ExtractTextExtended())))
                .ToArray();
            if (namedMatches.Length is 1)
                emotes = namedMatches;
            else if (availableEmotes.Length is 1)
                emotes = availableEmotes;
            else if (availableEmotes.Length > 1)
                ambiguous = true;
        }

        if (emotes.Length == 1)
            emote = emotes[0];
        else if (emotes.Length > 1)
            ambiguous = true;

        return emote is not null;
    }

    private void ActivateConflictSwitch(ModCollection collection, Mod target, Mod[] conflicts, string[] nativeCommands)
    {
        var stateChanged = false;
        foreach (var conflict in conflicts.Where(conflict => conflict != target).Distinct())
            stateChanged |= _collections.Editor.SetModState(collection, conflict, false);
        stateChanged |= _collections.Editor.SetModState(collection, target, true);

        if (nativeCommands.Length > 0)
            QueueEmoteCommand(nativeCommands[0], stateChanged);
        else if (stateChanged)
            RedrawLocalPlayer();
    }

    private IdentifiedEmote[] GetSelectedEmotes(Mod mod, ModSettings settings, out string[] selectedOptions)
    {
        settings.Settings.FixSize(mod);
        var context = new ModSettingContext(mod, settings);
        var selectedItems = new Dictionary<string, IIdentifiedObjectData>();
        var optionNames = new List<string>();

        foreach (var group in mod.Groups)
        {
            if (group.Condition is { } groupCondition && !groupCondition.Evaluate(context))
                continue;

            var setting = group.FixSetting(settings.Settings[group.Index]);
            switch (group.Type)
            {
                case GroupType.Single:
                {
                    if (group.Options.Count is 0)
                        break;

                    var index = setting.AsIndex;
                    var option = group.Options[index];
                    if (option.Condition is not { } condition || condition.Evaluate(context))
                    {
                        optionNames.Add(option.FullName);
                        _identifier.AddChangedItems(group.DataContainers[index], selectedItems);
                    }

                    break;
                }
                case GroupType.Multi:
                {
                    foreach (var (index, option) in group.Options.Index())
                    {
                        if (!setting.HasFlag(index) || option.Condition is { } condition && !condition.Evaluate(context))
                            continue;

                        optionNames.Add(option.FullName);
                        _identifier.AddChangedItems(group.DataContainers[index], selectedItems);
                    }

                    break;
                }
                case GroupType.Combining:
                {
                    var availableOptions = 0ul;
                    foreach (var (index, option) in group.Options.Index())
                    {
                        if (option.Condition is null || option.Condition.Evaluate(context))
                            availableOptions |= 1ul << index;
                    }

                    setting = new Setting(setting.Value & availableOptions);
                    foreach (var (index, option) in group.Options.Index())
                        if (setting.HasFlag(index))
                            optionNames.Add(option.FullName);

                    if (group.DataContainers.Count > setting.AsIndex)
                        _identifier.AddChangedItems(group.DataContainers[setting.AsIndex], selectedItems);
                    break;
                }
                case GroupType.Imc:
                    foreach (var option in group.Options)
                        if (option.IsEnabled(settings)
                         && (option.Condition is null || option.Condition.Evaluate(context)))
                            optionNames.Add(option.FullName);
                    break;
            }
        }

        selectedOptions = optionNames.ToArray();
        var emotes = selectedItems.Values.OfType<IdentifiedEmote>()
            .DistinctBy(entry => entry.Emote.RowId)
            .ToArray();
        if (emotes.Length > 0)
            return emotes;

        // Mods without an emote option can still replace one directly in their default files.
        var defaultItems = new Dictionary<string, IIdentifiedObjectData>();
        _identifier.AddChangedItems(mod.Default, defaultItems);
        return defaultItems.Values.OfType<IdentifiedEmote>()
            .DistinctBy(entry => entry.Emote.RowId)
            .ToArray();
    }

    private static bool ShareNameToken(string optionName, string emoteName)
    {
        var emoteTokens = NameTokens(emoteName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return NameTokens(optionName).Any(token => emoteTokens.Contains(token));
    }

    private static IEnumerable<string> NameTokens(string value)
    {
        var start = -1;
        for (var i = 0; i <= value.Length; ++i)
        {
            if (i < value.Length && char.IsLetterOrDigit(value[i]))
            {
                if (start < 0)
                    start = i;
                continue;
            }

            if (start >= 0)
            {
                if (i - start >= 4)
                    yield return value[start..i];
                start = -1;
            }
        }
    }

    private static string[] GetNativeEmoteCommands(Lumina.Excel.Sheets.Emote emote)
    {
        if (emote.TextCommand.ValueNullable is not { } textCommand)
            return [];

        return new[]
            {
                textCommand.Command.ExtractText(),
                textCommand.Alias.ExtractText(),
                textCommand.ShortCommand.ExtractText(),
                textCommand.ShortAlias.ExtractText(),
            }
            .Select(NormalizeNativeEmoteCommand)
            .Where(command => command is not null)
            .Select(command => command!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void ExecuteNativeEmote(string command)
    {
        try
        {
            var shell = RaptureShellModule.Instance();
            var ui    = UIModule.Instance();
            if (shell is null || ui is null)
                return;

            using var gameCommand = new Utf8String(command);
            shell->ExecuteCommandInner(&gameCommand, ui);
        }
        catch (Exception e)
        {
            Penumbra.Log.Warning($"Could not execute native emote command {command}: {e}");
        }
    }

    private static string? NormalizeNativeEmoteCommand(string command)
    {
        command = command.Trim();
        var commandEnd = command.IndexOfAny([' ', '\t', '\r', '\n']);
        if (commandEnd >= 0)
            command = command[..commandEnd];

        command = NormalizeCommand(command);
        return IsValidCommand(command) ? command : null;
    }

    private void QueueEmoteCommand(string command, bool redraw)
    {
        if (!redraw && _pendingRedrawActor == 0)
        {
            ExecuteNativeEmote(command);
            return;
        }

        var player = _objects.LocalPlayer;
        if (player is null)
        {
            _pendingEmoteCommand = null;
            _pendingRedrawActor   = 0;
            ExecuteNativeEmote(command);
            return;
        }

        _pendingEmoteCommand = command;
        if (_pendingRedrawActor == player.Address)
            return;

        _pendingRedrawActor = player.Address;
        _redraw.RedrawObject(player, RedrawType.Redraw);
    }

    private void OnGameObjectRedrawn(nint objectPtr, int _)
    {
        if (objectPtr != _pendingRedrawActor)
            return;

        var command = _pendingEmoteCommand;
        _pendingEmoteCommand = null;
        _pendingRedrawActor   = 0;
        if (command is not null)
            ExecuteNativeEmote(command);
    }

    private void RedrawLocalPlayer()
    {
        if (_objects.LocalPlayer is { } player)
            _redraw.RedrawObject(player, RedrawType.Redraw);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _redraw.GameObjectRedrawn -= OnGameObjectRedrawn;
        _communicator.ModDataChanged.Unsubscribe(OnModDataChanged);
        _communicator.ModSettingChanged.Unsubscribe(OnPotentialConflictSettingsChanged);
        _communicator.ModOptionChanged.Unsubscribe(OnModOptionChanged);
        _communicator.CollectionInheritanceChanged.Unsubscribe(OnPotentialConflictInheritanceChanged);
        _communicator.ModPathChanged.Unsubscribe(OnModPathChanged);
        _communicator.ModDiscoveryStarted.Unsubscribe(OnModDiscoveryStarted);
        _communicator.ModDiscoveryFinished.Unsubscribe(OnModDiscoveryFinished);
        _pendingEmoteCommand = null;
        _pendingRedrawActor   = 0;
        foreach (var command in _registered.Keys)
            _commands.RemoveHandler(command);
        _registered.Clear();
    }

    private sealed record PotentialModData(HashSet<Utf8GamePath> Paths, HashSet<IMetaIdentifier> Manipulations, HashSet<uint> Emotes);
}
