using Luna;
using Luna.Generators;
using Penumbra.Api.Wrappers;
using Penumbra.Mods;
using Penumbra.Mods.Settings;

namespace Penumbra.Api;

public sealed partial class ModAdapter(ModManagerAdapter parent, Mod mod)
    : IpcObjectManager.BasicAdapter(parent.Parent, parent.Owner, nameof(ModAdapter)), IpcObjectManager.IBasicAdapter
{
    public override Version Version
        => ModManagerAdapter.LocalVersion;

    public override bool IsDisposed
        => Parent is null;

    // Newer Luna wrappers expose adapter state through reserved IPC method IDs.
    [AdapterMethod(-1, AlwaysAlive = true)]
    private Version IpcVersion
        => new(1, 0);

    [AdapterMethod(-2, AlwaysAlive = true)]
    private bool IsDisposedForIpc
        => IsDisposed;

    [AdapterMethod(-3, AlwaysAlive = true)]
    public event Action? Disposed;

    protected override void InvokeDisposed()
        => Disposed?.Invoke();

    private Mod _mod = mod;

    [AdapterMethod(ModWrapper.Method.ModPath)]
    private string ModPath
        => _mod.ModPath.FullName;

    [AdapterMethod(ModWrapper.Method.Index)]
    private int Index
        => _mod.Index;

    [AdapterMethod(ModWrapper.Method.Name)]
    private string Name
        => _mod.Name;

    [AdapterMethod(ModWrapper.Method.Identifier)]
    private string Identifier
        => _mod.Identifier;

    [AdapterMethod(ModWrapper.Method.Author)]
    private string Author
        => _mod.Author;

    [AdapterMethod(ModWrapper.Method.Description)]
    private string Description
        => _mod.Description;

    [AdapterMethod(ModWrapper.Method.ModVersion)]
    private string ModVersion
        => _mod.Version;

    [AdapterMethod(ModWrapper.Method.Website)]
    private string Website
        => _mod.Website;

    [AdapterMethod(ModWrapper.Method.Image)]
    private string Image
        => _mod.Image;

    [AdapterMethod(ModWrapper.Method.SortName)]
    private string? SortName
        => _mod.Path.SortName;

    [AdapterMethod(ModWrapper.Method.Folder)]
    private string Folder
        => _mod.Path.Folder;

    [AdapterMethod(ModWrapper.Method.FullPath)]
    private string FullPath
        => _mod.Path.CurrentPath;

    [AdapterMethod(ModWrapper.Method.Favorite)]
    private bool Favorite
        => _mod.Favorite;

    [AdapterMethod(ModWrapper.Method.ImportDate)]
    private DateTimeOffset ImportDate
        => DateTimeOffset.FromUnixTimeMilliseconds(_mod.ImportDate);

    [AdapterMethod(ModWrapper.Method.LastConfigEdit)]
    private DateTimeOffset LastConfigEdit
        => DateTimeOffset.FromUnixTimeMilliseconds(_mod.LastConfigEdit);

    [AdapterMethod(ModWrapper.Method.LocalTags)]
    private IReadOnlyList<string> LocalTags
        => _mod.LocalTags;

    [AdapterMethod(ModWrapper.Method.ModTags)]
    private IReadOnlyList<string> ModTags
        => _mod.ModTags;

    [AdapterMethod(ModWrapper.Method.RequiredFeatures)]
    private ulong RequiredFeatures
        => (ulong)_mod.RequiredFeatures;

    [AdapterMethod(ModWrapper.Method.FindGroup)]
    private (int GroupIndex, ModObjectIdentifier Group) FindGroup(ModObjectIdentifier group)
        => group.FindGroup(_mod) is { } g ? (g.Index, ModObjectIdentifier.From(g)) : (-1, default);

    [AdapterMethod(ModWrapper.Method.FindOption)]
    private (int OptionIndex, ModObjectIdentifier Option) FindOption(ModObjectIdentifier optionIdentifier, int groupIndex)
    {
        if (groupIndex < 0 || groupIndex >= _mod.Groups.Count)
            return (-1, default);

        var group = _mod.Groups[groupIndex];
        return optionIdentifier.FindOption(group) is { } o ? (o.Index, ModObjectIdentifier.From(o)) : (-1, default);
    }

    protected override void DisposeInternal()
        => _mod = null!;
}
