using Dalamud.Game.Command;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Shell;
using FFXIVClientStructs.FFXIV.Component.Shell;
using Luna;
using Penumbra.Api.Enums;
using Penumbra.Collections;
using Penumbra.Collections.Manager;
using Penumbra.Communication;
using Penumbra.GameData.Data;
using Penumbra.Mods;
using Penumbra.Mods.Editor;
using Penumbra.Mods.Groups;
using Penumbra.Mods.Manager;
using Penumbra.Mods.Settings;
using Penumbra.Util;

namespace Penumbra.Services;

/// <summary> Registers per-mod commands that temporarily raise a mod's priority and optionally play its active emote. </summary>
public sealed unsafe class CustomModCommandService : IDisposable, IScopedService
{
    private const int DefaultCommandPriority = 1000;

    private readonly IFramework           _framework;
    private readonly ICommandManager      _commands;
    private readonly IObjectTable         _objects;
    private readonly ModManager           _mods;
    private readonly CollectionManager    _collections;
    private readonly CommunicatorService _communicator;
    private readonly ObjectIdentification _identifier;
    private readonly Dictionary<string, Mod>    _registered = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _issues     = new(StringComparer.OrdinalIgnoreCase);
    private readonly Hook<ShellCommandModule.Delegates.ExecuteCommandInner> _nativeCommandHook;
    private readonly List<ActiveOverride> _activeOverrides = [];
    private bool _executingNativeEmote;
    private bool _disposed;

    public CustomModCommandService(IFramework framework, ICommandManager commands, IGameInteropProvider interop,
        IObjectTable objects, ModManager mods, CollectionManager collections,
        CommunicatorService communicator, ObjectIdentification identifier)
    {
        _framework    = framework;
        _commands     = commands;
        _objects      = objects;
        _mods         = mods;
        _collections  = collections;
        _communicator = communicator;
        _identifier   = identifier;

        _nativeCommandHook = interop.HookFromAddress<ShellCommandModule.Delegates.ExecuteCommandInner>(
            (nint)ShellCommandModule.MemberFunctionPointers.ExecuteCommandInner, OnExecuteCommandInner);
        _nativeCommandHook.Enable();
        _communicator.ModDataChanged.Subscribe(OnModDataChanged, ModDataChanged.Priority.ModFileSystem);
        _communicator.ModOptionChanged.Subscribe(OnModOptionChanged, ModOptionChanged.Priority.CollectionStorage);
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

    public IdentifiedEmote[] GetCurrentEmoteCandidates(Mod mod, ModSettings settings)
    {
        var selected = GetSelectedEmotes(mod, settings, out _);
        return selected.Length > 0
            ? selected
            : mod.ChangedItems.Values.OfType<IdentifiedEmote>().DistinctBy(entry => entry.Emote.RowId).ToArray();
    }

    public bool IsCustomCommandConflictPair(Mod mod, Mod other, ModCollection collection)
        => HasCustomCommand(mod) && HasCustomCommand(other)
        || ResolvesConflictWithCustomCommand(mod, other, collection);

    public bool ResolvesConflictWithCustomCommand(Mod mod, IMod other, ModCollection collection)
    {
        return _activeOverrides.Any(active => active.Collection == collection
            && ReferenceEquals(collection.GetTempSettings(active.Mod.Index), active.AppliedSettings)
            && (mod == active.Mod || other == active.Mod)
            && collection.Conflicts(mod).Any(conflict => conflict.Solved && conflict.Mod2 == other));
    }

    private void OnModDataChanged(in ModDataChanged.Arguments arguments)
    {
        if (arguments.Type.HasFlag(ModDataChangeType.CustomCommand))
        {
            var mod = arguments.Mod;
            foreach (var active in _activeOverrides.Where(active => active.Mod == mod).ToArray())
                ReleaseActiveOverride(active);
            QueueRebuild();
        }
    }

    private void OnModOptionChanged(in ModOptionChanged.Arguments _)
        => QueueRebuild();

    private void OnModPathChanged(in ModPathChanged.Arguments arguments)
    {
        if (arguments.Type is ModPathChangeType.Deleted or ModPathChangeType.StartingReload)
        {
            var mod = arguments.Mod;
            foreach (var active in _activeOverrides.Where(active => active.Mod == mod).ToArray())
                ReleaseActiveOverride(active);
        }

        if (arguments.Type is not ModPathChangeType.StartingReload)
            QueueRebuild();
    }

    private void OnModDiscoveryStarted()
        => ReleaseActiveOverrides();

    private void OnModDiscoveryFinished()
    {
        ReleaseActiveOverrides();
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
                    HelpMessage = $"Raise the priority of {mod.Name}.",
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

        var collection = _collections.Active.Current;
        var (settings, _) = collection.GetActualSettings(mod.Index);
        if (settings is not { Enabled: true })
            return;

        if (!_collections.Editor.CanSetTemporarySettings(collection, mod, 0))
            return;

        if (_objects.LocalPlayer is null)
            return;

        ReleaseConflictingOverrides(collection, mod);

        (settings, _) = collection.GetActualSettings(mod.Index);
        if (settings is not { Enabled: true })
            return;

        var previousTemporary = collection.GetTempSettings(mod.Index);

        var priority = GetPriorityAboveEnabledMods(collection, mod);
        var overrideSettings = new TemporaryModSettings(mod, settings, $"custom command {command}")
        {
            Priority = new ModPriority(priority),
        };

        if (!_collections.Editor.SetTemporarySettings(collection, mod, overrideSettings))
            return;

        var active = new ActiveOverride(collection, mod, previousTemporary, overrideSettings, []);
        _activeOverrides.Add(active);
        _framework.RunOnFrameworkThread(() => ExecuteSelectedEmote(active));
    }

    private void ExecuteSelectedEmote(ActiveOverride active)
    {
        if (!_activeOverrides.Contains(active))
            return;

        // Resolve the mod's selected option settings directly. The collection cache only reports
        // winning files, so it can omit this mod while another conflicting mod has higher priority.
        var settings = active.Collection.GetActualSettings(active.Mod.Index).Settings;
        if (settings is not { Enabled: true })
            return;

        var emotes = GetSelectedEmotes(active.Mod, settings, out var selectedOptions);
        var availableEmotes = active.Mod.ChangedItems.Values.OfType<IdentifiedEmote>()
            .DistinctBy(entry => entry.Emote.RowId)
            .ToArray();

        if (active.Mod.CustomCommandEmoteId is > 0)
        {
            var candidates = emotes.Length > 0 ? emotes : availableEmotes;
            var chosen = candidates.FirstOrDefault(entry => entry.Emote.RowId == active.Mod.CustomCommandEmoteId);
            if (chosen is not null)
            {
                emotes = [chosen];
            }
            else if (emotes.Length > 1)
            {
                return;
            }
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
            {
                return;
            }
        }

        if (emotes.Length == 0)
        {
            return;
        }

        if (emotes.Length > 1)
        {
            return;
        }

        var nativeEmoteCommands = GetNativeEmoteCommands(emotes[0].Emote);
        if (nativeEmoteCommands.Length == 0)
        {
            return;
        }

        active.NativeEmoteCommands = nativeEmoteCommands;
        ExecuteNativeEmote(nativeEmoteCommands[0]);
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
            _executingNativeEmote = true;
            shell->ExecuteCommandInner(&gameCommand, ui);
        }
        catch (Exception e)
        {
            Penumbra.Log.Warning($"Could not execute native emote command {command}: {e}");
        }
        finally
        {
            _executingNativeEmote = false;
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

    private void OnExecuteCommandInner(ShellCommandModule* shell, Utf8String* command, UIModule* uiModule)
    {
        try
        {
            if (!_executingNativeEmote && command != null
             && NormalizeNativeEmoteCommand(command->ToString()) is { } invokedCommand)
                foreach (var active in _activeOverrides.Where(active
                             => active.NativeEmoteCommands.Contains(invokedCommand, StringComparer.OrdinalIgnoreCase)).ToArray())
                    ReleaseActiveOverride(active);
        }
        catch (Exception e)
        {
            Penumbra.Log.Warning($"Could not inspect an in-game command for an emote priority reset: {e}");
        }

        _nativeCommandHook.Original(shell, command, uiModule);
    }

    private int GetPriorityAboveEnabledMods(ModCollection collection, Mod target)
    {
        var highest = int.MinValue;
        foreach (var mod in _mods)
        {
            if (mod == target)
                continue;

            if (collection.GetActualSettings(mod.Index).Settings is { Enabled: true } settings)
                highest = Math.Max(highest, settings.Priority.Value);
        }

        return highest >= int.MaxValue ? int.MaxValue : Math.Max(DefaultCommandPriority, highest + 1);
    }

    private void ReleaseConflictingOverrides(ModCollection collection, Mod mod)
    {
        var conflicts = collection.Conflicts(mod).Select(conflict => conflict.Mod2).ToHashSet();
        foreach (var active in _activeOverrides.Where(active => active.Collection != collection
                     || active.Mod == mod || conflicts.Contains(active.Mod)).ToArray())
            ReleaseActiveOverride(active);
    }

    private void ReleaseActiveOverride(ActiveOverride active)
    {
        if (!_activeOverrides.Remove(active))
            return;

        var current = active.Collection.GetTempSettings(active.Mod.Index);
        // Another system may have replaced or edited these settings. Never overwrite that change.
        if (!ReferenceEquals(current, active.AppliedSettings))
            return;

        _collections.Editor.SetTemporarySettings(active.Collection, active.Mod, active.PreviousTemporarySettings,
            active.PreviousTemporarySettings?.Lock ?? 0);
    }

    private void ReleaseActiveOverrides()
    {
        foreach (var active in _activeOverrides.ToArray())
            ReleaseActiveOverride(active);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _nativeCommandHook.Dispose();
        _communicator.ModDataChanged.Unsubscribe(OnModDataChanged);
        _communicator.ModOptionChanged.Unsubscribe(OnModOptionChanged);
        _communicator.ModPathChanged.Unsubscribe(OnModPathChanged);
        _communicator.ModDiscoveryStarted.Unsubscribe(OnModDiscoveryStarted);
        _communicator.ModDiscoveryFinished.Unsubscribe(OnModDiscoveryFinished);
        ReleaseActiveOverrides();
        foreach (var command in _registered.Keys)
            _commands.RemoveHandler(command);
        _registered.Clear();
    }

    private sealed class ActiveOverride(ModCollection collection, Mod mod, TemporaryModSettings? previousTemporarySettings,
        TemporaryModSettings appliedSettings, string[] nativeEmoteCommands)
    {
        public readonly ModCollection Collection = collection;
        public readonly Mod Mod = mod;
        public readonly TemporaryModSettings? PreviousTemporarySettings = previousTemporarySettings;
        public readonly TemporaryModSettings AppliedSettings = appliedSettings;
        public string[] NativeEmoteCommands = nativeEmoteCommands;
    }
}
