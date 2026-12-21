using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameSample.Services;
using Shiny;
using Shiny.UniversalHubs;

namespace GameSample.Pages;

/// <summary>
/// The lobby and the field
/// </summary>
[ShellMap<ArenaPage>("Arena", registerRoute: false)]
public partial class ArenaViewModel(ShellServices shell, IPlatform platform, ArenaApp arena) : ObservableObject, IPageLifecycleAware
{
    IDisposable? search;

    public ArenaApp Arena => arena;
    public ObservableCollection<HubHostInfo> Hosts { get; } = new();

    [ObservableProperty] public partial string Name { get; set; } = Preferences.Get("Name", DeviceInfo.Current.Name);
    [ObservableProperty] public partial bool IsPlaying { get; set; }
    [ObservableProperty] public partial bool IsInLobby { get; set; } = true;
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string? LinkText { get; set; }
    [ObservableProperty] public partial string? News { get; set; }


    public void OnAppearing()
    {
        arena.Changed += this.OnChanged;
        this.Refresh();
    }


    public void OnDisappearing()
    {
        arena.Changed -= this.OnChanged;
        this.StopSearch();
    }


    void OnChanged(object? sender, EventArgs e) => platform.InvokeOnMainThread(this.Refresh);


    void Refresh()
    {
        this.IsPlaying = arena.Status is HubClientStatus.Connected or HubClientStatus.Reconnecting;
        this.IsInLobby = !this.IsPlaying;
        this.News = arena.News;
        if (this.IsPlaying)
            this.StopSearch();
        else
            this.search ??= arena.Find().Subscribe(x => platform.InvokeOnMainThread(() => this.Found(x)));
    }


    void StopSearch()
    {
        this.search?.Dispose();
        this.search = null;
        this.Hosts.Clear();
    }


    void Found(HubHostInfo host)
    {
        var known = this.Hosts.FirstOrDefault(x => x.Name == host.Name);
        if (known != null)
            this.Hosts.Remove(known);
        if (host.Transports.Count > 0)
            this.Hosts.Add(host);
    }


    /// <summary>
    /// A few times a second, from the page's frame timer
    /// </summary>
    public void ShowLink()
    {
        this.LinkText = arena.Status == HubClientStatus.Reconnecting ? "Link lost, coming back…" : arena.LinkText;
        this.News = arena.News;
    }


    [RelayCommand]
    Task Host() => this.Play(() => arena.Host(this.Name));

    [RelayCommand]
    Task Join(HubHostInfo host) => this.Play(() => arena.Join(host, this.Name));

    [RelayCommand]
    void Dash() => arena.Dash();

    [RelayCommand]
    Task Leave() => arena.Leave();


    async Task Play(Func<Task> start)
    {
        if (this.IsBusy)
            return;

        this.IsBusy = true;
        try
        {
            Preferences.Set("Name", this.Name);
            await start();
        }
        catch (Exception ex)
        {
            await arena.Leave();
            await shell.Dialogs.Alert("Arena", ex.Message);
        }
        finally
        {
            this.IsBusy = false;
            this.Refresh();
        }
    }
}
