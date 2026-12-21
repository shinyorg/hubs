using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiny;
using Shiny.UniversalHubs;
using MeshSample.Services;

namespace MeshSample.Pages;

/// <summary>
/// One node: a note (acked), a ping (a call with an answer), a file and a stream (best-effort media) - each
/// crossing however many hops lie between
/// </summary>
[ShellMap<NodePage>("Node")]
public partial class NodeViewModel(ShellServices shell, IPlatform platform, MeshApp app) : ObservableObject, IPageLifecycleAware
{
    string nodeId = "";

    public ObservableCollection<NodeEvent> Events { get; } = new();

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Detail { get; set; } = "";
    [ObservableProperty] public partial string Text { get; set; } = "";
    [ObservableProperty] public partial string? Progress { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PingCommand), nameof(SendFileCommand), nameof(StreamCommand))]
    public partial bool IsIdle { get; set; } = true;


    public void OnAppearing()
    {
        this.nodeId = app.Selected ?? "";
        this.Events.Clear();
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
    async Task Send()
    {
        var text = this.Text?.Trim();
        if (!String.IsNullOrEmpty(text))
        {
            this.Text = "";
            await this.Run("Sending…", () => app.SendNote(this.nodeId, text));
        }
    }


    [RelayCommand(CanExecute = nameof(IsIdle))]
    Task Ping() => this.Run("Pinging…", () => app.PingNode(this.nodeId));


    [RelayCommand(CanExecute = nameof(IsIdle))]
    async Task SendFile()
    {
        var file = await FilePicker.Default.PickAsync();
        if (file != null)
        {
            void Report(HubTransferProgress p) => platform.InvokeOnMainThread(() => this.Progress = p.BytesToTransfer is > 0
                ? $"Sending {file.FileName}: {(double)p.BytesTransferred / p.BytesToTransfer.Value:P0}, {p.BytesPerSecond / 1024} KB/s"
                : $"Sending {file.FileName}: {p.BytesTransferred / 1024} KB");
            await this.Run($"Sending {file.FileName}…", () => app.SendFile(this.nodeId, file, Report));
        }
    }


    [RelayCommand(CanExecute = nameof(IsIdle))]
    Task Stream() => this.Run("Streaming for 5 seconds…", () => app.Stream(this.nodeId));


    async Task Run(string progress, Func<Task> action)
    {
        this.IsIdle = false;
        this.Progress = progress;
        try
        {
            await action();
        }
        catch (MeshDeliveryException)
        {
            await shell.Dialogs.Alert(this.Name, $"{this.Name} couldn't be reached - every way to it was tried until the delivery timeout");
        }
        catch (Exception ex)
        {
            await shell.Dialogs.Alert(this.Name, ex.Message);
        }
        finally
        {
            this.Progress = null;
            this.IsIdle = true;
        }
    }


    void OnChanged(object? sender, EventArgs e) => platform.InvokeOnMainThread(this.Refresh);


    void Refresh()
    {
        this.Name = app.NameOf(this.nodeId);
        var node = app.Mesh.Nodes.FirstOrDefault(x => x.NodeId == this.nodeId);
        this.Detail = node is null
            ? $"Node {this.nodeId[..Math.Min(6, this.nodeId.Length)]} - not heard from lately; messages still try every way there"
            : node.Hops == 1
                ? $"Node {this.nodeId[..6]} - your neighbour"
                : $"Node {this.nodeId[..6]} - {node.Hops} hops away, through {app.NameOf(node.Via)}";

        foreach (var e in app.EventsOf(this.nodeId).Skip(this.Events.Count))
            this.Events.Add(e);
    }
}
