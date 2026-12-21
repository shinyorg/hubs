using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiny;
using Shiny.UniversalHubs;
using Sample.Hub;
using Sample.Services;

namespace Sample.Pages;

/// <summary>
/// Pairing, signing in, permissions, call limits, client streams and compression, each on a button
/// </summary>
[ShellMap<ClubPage>("Club")]
public partial class ClubViewModel(
    ShellServices shell,
    IPlatform platform,
    ClubHost club,
    IUniversalHubClient<IClubHub> client,
    IHubPairings pairings,
    PlayerSettings settings
) : ObservableObject, IPageLifecycleAware
{
    IDisposable? scan;
    HubHostInfo? visiting;
    bool refreshing;

    public ObservableCollection<HostItem> Hosts { get; } = new();
    [ObservableProperty] public partial IReadOnlyList<ClubCall> Log { get; set; } = [];
    [ObservableProperty] public partial IReadOnlyList<PairedDevice> Paired { get; set; } = [];
    [ObservableProperty] public partial string HostStatus { get; set; } = "Closed";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string Result { get; set; } = "";
    [ObservableProperty] public partial string CountText { get; set; } = "Count - anyone";
    [ObservableProperty] public partial bool IsVisiting { get; set; }

    public double GuestOpacity => Chosen(DemoAccounts.Guest);
    public double MemberOpacity => Chosen(DemoAccounts.Member);
    public double AdminOpacity => Chosen(DemoAccounts.Admin);
    static double Chosen(string role) => ClubRole.Current == role ? 1 : 0.4;

    public bool IsOpen
    {
        get => club.IsOpen;
        set
        {
            if (value != club.IsOpen)
                _ = this.Run(value ? club.Open : club.Close);
        }
    }


    public void OnAppearing()
    {
        club.Changed += this.OnClubChanged;
        client.StatusChanged += this.OnStatus;
        client.Hub.Counted += this.OnCounted;
        client.Hub.Announced += this.OnAnnounced;
        this.Refresh();
        _ = this.LoadPaired();

        this.Hosts.Clear();
        this.scan = client.DiscoverAll().Subscribe(
            found => platform.InvokeOnMainThread(() => this.OnFound(found)),
            ex => platform.InvokeOnMainThread(() => this.Result = ex.Message)
        );
    }


    public void OnDisappearing()
    {
        club.Changed -= this.OnClubChanged;
        client.StatusChanged -= this.OnStatus;
        client.Hub.Counted -= this.OnCounted;
        client.Hub.Announced -= this.OnAnnounced;
        this.scan?.Dispose();
        this.scan = null;
    }


    void OnFound(HubHostInfo info)
    {
        var existing = this.Hosts.FirstOrDefault(x => x.Info.Key == info.Key);
        if (info.Transports.Count == 0)
        {
            if (existing != null)
                this.Hosts.Remove(existing);
        }
        else if (existing == null)
        {
            this.Hosts.Add(new HostItem(info));
        }
        else
        {
            existing.Update(info);
        }
    }


    // ---- visiting ----

    [RelayCommand]
    Task Visit(HostItem item) => this.Run(() => this.Connect(item.Info));


    async Task Connect(HubHostInfo host)
    {
        this.visiting = host;
        this.Result = "Connecting. The first time, both devices ask about a code.";
        await client.Connect(host, new HubConnectOptions(settings.Name));
        this.Result = $"The host knows you as {await client.Hub.WhoAmI()}";
        await this.LoadPaired();
    }


    [RelayCommand]
    Task Leave() => this.Run(client.Disconnect);


    /// <summary>
    /// A connection keeps the user it signed in with, so someone else means a new one
    /// </summary>
    [RelayCommand]
    Task SignIn(string role) => this.Run(async () =>
    {
        ClubRole.Current = role;
        this.OnPropertyChanged(nameof(this.GuestOpacity));
        this.OnPropertyChanged(nameof(this.MemberOpacity));
        this.OnPropertyChanged(nameof(this.AdminOpacity));

        if (client.Status == HubClientStatus.Connected && this.visiting is { } host)
        {
            await client.Disconnect();
            await this.Connect(host);
        }
    });


    [RelayCommand]
    Task Count() => this.Call(async () => $"You made it {await client.Hub.Count()}");


    [RelayCommand]
    Task Reset() => this.Call(async () =>
    {
        await client.Hub.Reset();
        return "Reset";
    });


    [RelayCommand]
    Task Announce() => this.Call(async () =>
    {
        await client.Hub.Announce($"{settings.Name} says hello");
        return "Announced to everyone here";
    });


    [RelayCommand]
    Task Flood() => this.Call(async () =>
    {
        var started = Stopwatch.GetTimestamp();
        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => this.CallSlow()));
        return $"{answers.Count(x => x)} ran, {answers.Count(x => !x)} refused, in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s. The hub runs 2 at once and lets 2 wait.";
    });

    async Task<bool> CallSlow()
    {
        try
        {
            await client.Hub.Slow();
            return true;
        }
        catch (HubRemoteException ex) when (ex.RemoteErrorType == HubRemoteException.TooManyCalls)
        {
            return false;
        }
    }


    [RelayCommand]
    Task Upload() => this.Call(async () =>
    {
        var started = Stopwatch.GetTimestamp();
        var total = await client.Hub.Upload(Chunks());
        var seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        return $"{total / 1024} KB in {seconds:0.0} s, {total / 1024 / seconds:0} KB/s over {TransportDriver.Describe(client.Transport)}";
    });

    // asked for a chunk at a time, no faster than the link and the hub take them
    static async IAsyncEnumerable<byte[]> Chunks()
    {
        for (var i = 0; i < 128; i++)
        {
            await Task.Yield();
            var chunk = new byte[8 * 1024];
            Random.Shared.NextBytes(chunk);   // nothing to compress
            yield return chunk;
        }
    }


    [RelayCommand]
    Task Compress() => this.Call(async () =>
    {
        var text = String.Join(' ', Enumerable.Range(0, 2000).Select(i => $"Line {i} of a text that says much the same."));
        var before = await client.Hub.Received();
        var length = await client.Hub.Measure(text);
        var arrived = await client.Hub.Received() - before;
        return $"{length:N0} characters took about {arrived:N0} bytes";
    });


    async Task Call(Func<Task<string>> call)
    {
        try
        {
            this.Result = await call();
        }
        catch (HubRemoteException ex) when (ex.RemoteErrorType == HubRemoteException.NotAllowed)
        {
            this.Result = $"⛔️ Refused by the host. You are here as {ClubRole.Current}.";
        }
        catch (Exception ex)
        {
            this.Result = ex.Message;
        }
    }


    // ---- paired devices ----

    [RelayCommand]
    Task Forget(PairedDevice device) => this.Run(async () =>
    {
        await pairings.Forget(device.Id);
        await this.LoadPaired();
    });

    async Task LoadPaired() => this.Paired = await pairings.GetAll();


    [RelayCommand]
    Task Transports() => shell.Navigator.NavigateToTransports();


    // ---- what happens elsewhere ----

    void OnCounted(int count) => platform.InvokeOnMainThread(() => this.CountText = $"Count - anyone ({count})");
    void OnAnnounced(string text) => platform.InvokeOnMainThread(() => this.Result = $"📣 {text}");
    void OnStatus(object? sender, HubStatusChangedEventArgs e) => platform.InvokeOnMainThread(this.Refresh);

    // a busy visitor makes many calls: one refresh covers all that came before it
    void OnClubChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref this.refreshing, true))
            return;

        platform.InvokeOnMainThread(() =>
        {
            Interlocked.Exchange(ref this.refreshing, false);
            this.Refresh();
            // someone may have paired with this club just now
            _ = this.LoadPaired();
        });
    }


    void Refresh()
    {
        this.OnPropertyChanged(nameof(this.IsOpen));
        this.HostStatus = club.IsOpen
            ? $"Open over {club.OpenOver} · {club.BytesIn / 1024:N0} KB in, {club.BytesOut / 1024:N0} KB out · {club.TooManyCalls} calls over the limit"
            : "Closed";
        this.Log = club.Log;
        this.IsVisiting = client.Status is HubClientStatus.Connected or HubClientStatus.Reconnecting;
        this.Status = client.Status switch
        {
            HubClientStatus.Connected => $"Visiting {this.visiting?.Name} over {TransportDriver.Describe(client.Transport)}, encrypted",
            HubClientStatus.Disconnected => "Sign in as someone, then tap a club",
            var other => other.ToString()
        };
    }


    async Task Run(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            this.Result = ex.Message;
        }
        this.Refresh();
    }
}
