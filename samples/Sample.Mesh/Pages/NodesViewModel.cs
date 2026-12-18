using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiny;
using Shiny.UniversalHubs;
using MeshSample.Services;

namespace MeshSample.Pages;

/// <summary>
/// Every node this one has heard from, and the way to it
/// </summary>
[ShellMap<NodesPage>("Nodes")]
public partial class NodesViewModel(ShellServices shell, IPlatform platform, MeshApp app) : ObservableObject, IPageLifecycleAware
{
    public ObservableCollection<NodeItem> Nodes { get; } = new();
    [ObservableProperty] public partial string Summary { get; set; } = "";


    public void OnAppearing()
    {
        app.Changed += this.OnChanged;
        app.Mesh.NeighborsChanged += this.OnChanged;
        this.Refresh();
    }


    public void OnDisappearing()
    {
        app.Changed -= this.OnChanged;
        app.Mesh.NeighborsChanged -= this.OnChanged;
    }


    [RelayCommand]
    Task Open(NodeItem node)
    {
        app.Selected = node.NodeId;
        return shell.Navigator.NavigateToNode();
    }


    void OnChanged(object? sender, EventArgs e) => platform.InvokeOnMainThread(this.Refresh);


    void Refresh()
    {
        var mesh = app.Mesh;
        var neighbors = mesh.Neighbors.ToDictionary(x => x.NodeId);
        var items = mesh.Nodes
            .OrderBy(x => x.Hops)
            .ThenBy(x => app.NameOf(x.NodeId), StringComparer.CurrentCultureIgnoreCase)
            .Select(x => new NodeItem(
                x.NodeId,
                app.NameOf(x.NodeId),
                Describe(x, neighbors.GetValueOrDefault(x.NodeId), app.NameOf(x.Via), app.PlatformOf(x.NodeId))
            ))
            .ToList();

        this.Nodes.Clear();
        foreach (var item in items)
            this.Nodes.Add(item);

        this.Summary = $"{mesh.Neighbors.Count} linked directly (up to a few), the rest reached through them. A node shows up here once it has been heard from.";
    }


    static string Describe(MeshNodeInfo node, MeshNeighbor? neighbor, string via, string? platform)
    {
        var where = neighbor is not null
            ? $"Neighbour - linked {(neighbor.Dialed ? "by you" : "by them")}, it has {neighbor.Neighbors} link{(neighbor.Neighbors == 1 ? "" : "s")}"
            : $"{node.Hops} hops, through {via}";
        var heard = (int)(DateTimeOffset.UtcNow - node.LastHeard).TotalSeconds;
        return $"{where} · heard {heard} s ago{(platform is null ? "" : $" · {platform}")}";
    }
}


public record NodeItem(string NodeId, string Name, string Detail);
