using Dalamud.Utility;
using Luna;
using Penumbra.Communication;
using Penumbra.Files;
using Penumbra.GameData.Data;
using Penumbra.GameData.Structs;
using Penumbra.Services;

namespace Penumbra.Mods.Manager;

[Flags]
public enum ModDataChangeType : uint
{
    None                  = 0x000000,
    Name                  = 0x000001,
    Author                = 0x000002,
    Description           = 0x000004,
    Version               = 0x000008,
    Website               = 0x000010,
    Deletion              = 0x000020,
    Migration             = 0x000040,
    ModTags               = 0x000080,
    ImportDate            = 0x000100,
    Favorite              = 0x000200,
    LocalTags             = 0x000400,
    Note                  = 0x000800,
    Image                 = 0x001000,
    DefaultChangedItems   = 0x002000,
    PreferredChangedItems = 0x004000,
    RequiredFeatures      = 0x008000,
    FileSystemFolder      = 0x010000,
    FileSystemSortOrder   = 0x020000,
    LastConfigEdit        = 0x040000,
    Identifier            = 0x080000,
    PageNames             = 0x100000,
    AddedIdentifier       = 0x200000,
    IgnorePages           = 0x400000,
    CustomCommand         = 0x800000,
}

public sealed class ModDataEditor(SaveService saveService, CommunicatorService communicatorService, ItemData itemData, LocalModDatabase database)
    : IScopedService
{
    public SaveService SaveService
        => saveService;

    /// <summary> Create the file containing the meta information about a mod from scratch. </summary>
    public Mod CreateMeta(DirectoryInfo directory, string? name, string? author, string? description, string? version,
        string? website, params string[] tags)
    {
        var mod = new Mod(directory);
        mod.Name             = name.IsNullOrEmpty() ? mod.Name : name;
        mod.Author           = author ?? mod.Author;
        mod.Description      = description ?? mod.Description;
        mod.Version          = version ?? mod.Version;
        mod.Website          = website ?? mod.Website;
        mod.ModTags          = tags;
        mod.StableIdentifier = Guid.NewGuid();
        return mod;
    }

    public void ChangeModName(Mod mod, string newName)
    {
        if (mod.Name == newName)
            return;

        var oldName = mod.Name;
        mod.Name = newName;
        saveService.QueueSave(new ModMeta(saveService, mod));
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.Name, mod, oldName));
    }

    public void ChangeModAuthor(Mod mod, string newAuthor)
    {
        if (mod.Author == newAuthor)
            return;

        mod.Author = newAuthor;
        saveService.QueueSave(new ModMeta(saveService, mod));
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.Author, mod, null));
    }

    public void ChangeModDescription(Mod mod, string newDescription)
    {
        if (mod.Description == newDescription)
            return;

        mod.Description = newDescription;
        saveService.QueueSave(new ModMeta(saveService, mod));
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.Description, mod, null));
    }

    public void ChangeModVersion(Mod mod, string newVersion)
    {
        if (mod.Version == newVersion)
            return;

        mod.Version = newVersion;
        saveService.QueueSave(new ModMeta(saveService, mod));
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.Version, mod, null));
    }

    public void ChangeModWebsite(Mod mod, string newWebsite)
    {
        if (mod.Website == newWebsite)
            return;

        mod.Website = newWebsite;
        saveService.QueueSave(new ModMeta(saveService, mod));
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.Website, mod, null));
    }

    public void ChangeRequiredFeatures(Mod mod, FeatureFlags flags)
    {
        if (mod.RequiredFeatures == flags)
            return;

        mod.RequiredFeatures = flags;
        saveService.QueueSave(new ModMeta(saveService, mod));
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.RequiredFeatures, mod, null));
    }

    public bool ForceIdentifier(Mod mod, Guid newGuid)
    {
        if (newGuid == Guid.Empty || mod.StableIdentifier == newGuid || mod.SubObjects.ContainsKey(newGuid))
            return false;

        mod.StableIdentifier = newGuid;
        saveService.QueueSave(new ModMeta(saveService, mod));
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.Identifier, mod, null));
        return true;
    }

    public void ChangeModTag(Mod mod, int tagIdx, string newTag)
        => ChangeTag(mod, tagIdx, newTag, false);

    public void ChangeLocalTag(Mod mod, int tagIdx, string newTag)
        => ChangeTag(mod, tagIdx, newTag, true);

    public void ChangeModFavorite(Mod mod, bool state)
    {
        if (mod.Favorite == state)
            return;

        mod.Favorite = state;
        database.UpsertModProperty(mod, p => new LocalModDatabase.ModData { Favorite = mod.Favorite });
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.Favorite, mod, null));
    }

    public void ChangeIgnorePages(Mod mod, bool value)
    {
        if (mod.IgnorePages == value)
            return;

        mod.IgnorePages = value;
        database.UpsertModProperty(mod, p => new LocalModDatabase.ModData { IgnorePages = mod.IgnorePages });
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.IgnorePages, mod, null));
    }

    public void ChangeCustomCommand(Mod mod, bool enabled, string command)
    {
        command = command.Trim();
        if (mod.CustomCommandEnabled == enabled && mod.CustomCommand == command)
            return;

        mod.CustomCommandEnabled = enabled;
        mod.CustomCommand        = command;
        database.UpsertModProperty(mod, p => new LocalModDatabase.ModData
        {
            CustomCommandEnabled = mod.CustomCommandEnabled,
            CustomCommand        = mod.CustomCommand,
        });
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.CustomCommand, mod, null));
    }

    public void ChangeCustomCommandEmote(Mod mod, uint emoteId)
    {
        if (mod.CustomCommandEmoteId == emoteId)
            return;

        mod.CustomCommandEmoteId = emoteId;
        database.UpsertModProperty(mod, p => new LocalModDatabase.ModData
        {
            CustomCommandEmoteId = mod.CustomCommandEmoteId,
        });
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.CustomCommand, mod, null));
    }

    public void ChangeModImportDate(Mod mod, long timeStamp)
    {
        if (mod.ImportDate == timeStamp)
            return;

        mod.ImportDate = timeStamp;
        database.UpsertModProperty(mod, p => new LocalModDatabase.ModData { ImportDate = mod.ImportDate });
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.ImportDate, mod, null));
    }

    public void ChangeLastConfigEdit(Mod mod, long timeStamp)
    {
        if (mod.LastConfigEdit == timeStamp)
            return;

        mod.LastConfigEdit = timeStamp;
        database.UpsertModProperty(mod, p => new LocalModDatabase.ModData { LastConfigEdit = mod.LastConfigEdit });
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.LastConfigEdit, mod, null));
    }

    public void ChangeModNote(Mod mod, string newNote)
    {
        if (mod.Note == newNote)
            return;

        mod.Note = newNote;
        database.UpsertModProperty(mod, p => new LocalModDatabase.ModData { Note = mod.Note });
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.Favorite, mod, null));
    }

    public void ChangePageName(Mod mod, int page, string newName)
    {
        var oldName = string.Empty;
        if (newName.Length is 0)
        {
            if (!mod.PageNames.Remove(page))
                return;
        }
        else if (mod.PageNames.TryGetValue(page, out oldName) && oldName == newName)
        {
            return;
        }
        else
        {
            mod.PageNames[page] = newName;
        }

        saveService.QueueSave(new ModMeta(saveService, mod));
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.PageNames, mod, oldName ?? string.Empty));
    }

    private void ChangeTag(Mod mod, int tagIdx, string newTag, bool local)
    {
        var which = local ? mod.LocalTags : mod.ModTags;
        if (tagIdx < 0 || tagIdx > which.Count)
            return;

        ModDataChangeType flags;
        if (tagIdx == which.Count)
        {
            flags = UpdateTags(mod, local ? null : which.Append(newTag), local ? which.Append(newTag) : null);
        }
        else
        {
            var tmp = which.ToArray();
            tmp[tagIdx] = newTag;
            flags       = UpdateTags(mod, local ? null : tmp, local ? tmp : null);
        }

        if (flags.HasFlag(ModDataChangeType.ModTags))
            saveService.QueueSave(new ModMeta(saveService, mod));

        if (flags.HasFlag(ModDataChangeType.LocalTags))
        {
            var localTags = mod.LocalTags.ToHashSet();
            database.UpsertModProperty(mod, p => new LocalModDatabase.ModData { LocalTags = localTags });
        }

        if (flags != 0)
            communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(flags, mod, null));
    }

    public void MoveDataFile(DirectoryInfo oldMod, DirectoryInfo newMod)
    {
        try
        {
            database.Move(oldMod.Name, newMod.Name);
        }
        catch (Exception e)
        {
            Penumbra.Log.Error($"Could not move local data entry {oldMod.Name} to {newMod.Name}:\n{e}");
        }
    }

    public void AddPreferredItem(Mod mod, CustomItemId id, bool toDefault, bool cleanExisting)
    {
        if (CleanExisting(mod.PreferredChangedItems))
        {
            ++mod.LastChangedItemsUpdate;
            var preferred = mod.PreferredChangedItems.Select(i => i.Id).ToHashSet();
            database.UpsertModProperty(mod, p => new LocalModDatabase.ModData { PreferredChangedItems = preferred });
            communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.PreferredChangedItems, mod, null));
        }

        if (toDefault && CleanExisting(mod.DefaultPreferredItems))
        {
            saveService.QueueSave(new ModMeta(saveService, mod));
            communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.DefaultChangedItems, mod, null));
        }

        bool CleanExisting(HashSet<CustomItemId> items)
        {
            if (!items.Add(id))
                return false;

            if (!cleanExisting)
                return true;

            var it1Exists = itemData.Primary.TryGetValue(id, out var it1);
            var it2Exists = itemData.Secondary.TryGetValue(id, out var it2);
            var it3Exists = itemData.Tertiary.TryGetValue(id, out var it3);

            foreach (var item in items.ToArray())
            {
                if (item == id)
                    continue;

                if (it1Exists
                 && itemData.Primary.TryGetValue(item, out var oldItem1)
                 && oldItem1.PrimaryId == it1.PrimaryId
                 && oldItem1.Type == it1.Type)
                    items.Remove(item);

                else if (it2Exists
                      && itemData.Primary.TryGetValue(item, out var oldItem2)
                      && oldItem2.PrimaryId == it2.PrimaryId
                      && oldItem2.Type == it2.Type)
                    items.Remove(item);

                else if (it3Exists
                      && itemData.Primary.TryGetValue(item, out var oldItem3)
                      && oldItem3.PrimaryId == it3.PrimaryId
                      && oldItem3.Type == it3.Type)
                    items.Remove(item);
            }

            return true;
        }
    }

    public void RemovePreferredItem(Mod mod, CustomItemId id, bool fromDefault)
    {
        if (!fromDefault && mod.PreferredChangedItems.Remove(id))
        {
            var preferred = mod.PreferredChangedItems.Select(i => i.Id).ToHashSet();
            ++mod.LastChangedItemsUpdate;
            database.UpsertModProperty(mod, p => new LocalModDatabase.ModData { PreferredChangedItems = preferred });
            communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.PreferredChangedItems, mod, null));
        }

        if (fromDefault && mod.DefaultPreferredItems.Remove(id))
        {
            saveService.QueueSave(new ModMeta(saveService, mod));
            communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.DefaultChangedItems, mod, null));
        }
    }

    public void ClearInvalidPreferredItems(Mod mod)
    {
        var currentChangedItems = mod.ChangedItems.Values.OfType<IdentifiedItem>().Select(i => i.Item.Id).Distinct().ToHashSet();
        var newSet              = new HashSet<CustomItemId>(mod.PreferredChangedItems.Count);

        if (CheckItems(mod.PreferredChangedItems))
        {
            mod.PreferredChangedItems = newSet;
            var preferred = mod.PreferredChangedItems.Select(i => i.Id).ToHashSet();
            ++mod.LastChangedItemsUpdate;
            database.UpsertModProperty(mod, p => new LocalModDatabase.ModData { PreferredChangedItems = preferred });
            communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.PreferredChangedItems, mod, null));
        }

        newSet = new HashSet<CustomItemId>(mod.DefaultPreferredItems.Count);
        if (CheckItems(mod.DefaultPreferredItems))
        {
            mod.DefaultPreferredItems = newSet;
            saveService.QueueSave(new ModMeta(saveService, mod));
            communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.DefaultChangedItems, mod, null));
        }

        return;

        bool CheckItems(HashSet<CustomItemId> set)
        {
            var changes = false;
            foreach (var item in set)
            {
                if (currentChangedItems.Contains(item))
                    newSet.Add(item);
                else
                    changes = true;
            }

            return changes;
        }
    }

    public void ResetPreferredItems(Mod mod)
    {
        if (mod.PreferredChangedItems.SetEquals(mod.DefaultPreferredItems))
            return;

        mod.PreferredChangedItems.Clear();
        mod.PreferredChangedItems.UnionWith(mod.DefaultPreferredItems);
        ++mod.LastChangedItemsUpdate;
        var preferred = mod.PreferredChangedItems.Select(i => i.Id).ToHashSet();
        database.UpsertModProperty(mod, p => new LocalModDatabase.ModData { PreferredChangedItems = preferred });
        communicatorService.ModDataChanged.Invoke(new ModDataChanged.Arguments(ModDataChangeType.PreferredChangedItems, mod, null));
    }

    internal static ModDataChangeType UpdateTags(Mod mod, IEnumerable<string>? newModTags, IEnumerable<string>? newLocalTags)
    {
        if (newModTags is null && newLocalTags is null)
            return 0;

        ModDataChangeType type = 0;
        if (newModTags is not null)
        {
            var modTags = newModTags.Where(t => t.Length > 0).Distinct().ToArray();
            if (!modTags.SequenceEqual(mod.ModTags))
            {
                newLocalTags ??= mod.LocalTags;
                mod.ModTags  =   modTags;
                type         |=  ModDataChangeType.ModTags;
            }
        }

        if (newLocalTags is not null)
        {
            var localTags = newLocalTags.Where(t => t.Length > 0 && !mod.ModTags.Contains(t)).Distinct().ToArray();
            if (!localTags.SequenceEqual(mod.LocalTags))
            {
                mod.LocalTags =  localTags;
                type          |= ModDataChangeType.LocalTags;
            }
        }

        return type;
    }
}
