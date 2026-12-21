using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiny;
using MeshSample.Services;

namespace MeshSample.Pages;

/// <summary>
/// The room: posts broadcast to every node, however many hops away
/// </summary>
[ShellMap<RoomPage>("Room", registerRoute: false)]
public partial class RoomViewModel(ShellServices shell, IPlatform platform, MeshApp app) : ObservableObject, IPageLifecycleAware
{
    public ObservableCollection<RoomLine> Lines { get; } = new();

    [ObservableProperty] public partial string Text { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "Joining the mesh…";
    [ObservableProperty] public partial string NodesText { get; set; } = "Nodes";


    public async void OnAppearing()
    {
        app.Changed += this.OnChanged;
        app.Mesh.NeighborsChanged += this.OnChanged;
        this.Refresh();
        try
        {
            await app.Start();
        }
        catch (Exception ex)
        {
            await shell.Dialogs.Alert("Mesh", ex.Message);
        }
        this.Refresh();
    }


    public void OnDisappearing()
    {
        app.Changed -= this.OnChanged;
        app.Mesh.NeighborsChanged -= this.OnChanged;
    }


    [RelayCommand]
    async Task Send()
    {
        var text = this.Text?.Trim();
        if (!String.IsNullOrEmpty(text))
        {
            this.Text = "";
            await this.Try(() => app.Post(text));
        }
    }


    [RelayCommand]
    Task Nodes() => shell.Navigator.NavigateToNodes();


    [RelayCommand]
    async Task Rename()
    {
        var name = await shell.Dialogs.Prompt("Your name", "What others see", initialValue: app.MyName, maxLength: 20);
        if (!String.IsNullOrWhiteSpace(name))
        {
            app.MyName = name.Trim();
            await this.Try(app.AnnounceMe);
        }
    }


    async Task Try(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            await shell.Dialogs.Alert("Mesh", ex.Message);
        }
    }


    partial void OnTextChanged(string value)
    {
        if (!String.IsNullOrEmpty(value))
            _ = this.Try(app.IAmTyping);
    }


    void OnChanged(object? sender, EventArgs e) => platform.InvokeOnMainThread(this.Refresh);


    void Refresh()
    {
        var mesh = app.Mesh;
        var neighbors = mesh.Neighbors.Count;
        var further = mesh.Nodes.Count(x => x.Hops > 1);
        this.Status = !mesh.IsRunning
            ? "Joining the mesh…"
            : neighbors == 0
                ? $"You are {app.MyName} ({mesh.NodeId[..6]}) - looking for neighbours…"
                : $"You are {app.MyName} - {neighbors} neighbour{(neighbors == 1 ? "" : "s")}{(further == 0 ? "" : $", {further} further away")}";
        if (app.Typist is { } typist)
            this.Status = $"{typist} is typing…";
        this.NodesText = $"Nodes ({mesh.Nodes.Count})";

        foreach (var line in app.Room.Skip(this.Lines.Count))
            this.Lines.Add(line);
    }
}
