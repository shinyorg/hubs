using Shiny.UniversalHubs.Scenarios;
using Microsoft.Maui.Controls.Shapes;

namespace Shiny.UniversalHubs.DeviceTests;

/// <summary>
/// What this device is doing, for whoever is watching it: its host name and transports, what its scenario host sees
/// (clients, transfers) when the other device is the client, and the run in progress when this one is. The runner never
/// touches the UI - everything goes through the DevFlow extension.
/// </summary>
public class MainPage : ContentPage
{
    readonly DeviceTestState state;
    readonly ScenarioDriver driver;
    readonly ScenarioHostState hostState;
    readonly Label header = new() { FontSize = 18, FontAttributes = FontAttributes.Bold };
    readonly Label transports = new() { FontSize = 13 };
    readonly Label host = new() { FontSize = 13 };
    readonly Label run = new() { FontSize = 13 };


    public MainPage(DeviceTestState state, ScenarioDriver driver, ScenarioHostState hostState)
    {
        this.state = state;
        this.driver = driver;
        this.hostState = hostState;
        this.Title = "Universal Hubs device tests";
        this.Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(20),
                Spacing = 12,
                Children =
                {
                    this.header,
                    new Border { StrokeShape = new RoundRectangle { CornerRadius = 8 }, Padding = 12, Content = this.transports },
                    new Border { StrokeShape = new RoundRectangle { CornerRadius = 8 }, Padding = 12, Content = this.host },
                    new Border { StrokeShape = new RoundRectangle { CornerRadius = 8 }, Padding = 12, Content = this.run }
                }
            }
        };
        driver.Changed += () => this.Dispatcher.Dispatch(this.ShowRun);
        hostState.Changed += () => this.Dispatcher.Dispatch(this.ShowHost);

        // the elapsed time keeps moving while a long scenario (a 5 MB file over Bluetooth) has nothing new to say
        var ticker = this.Dispatcher.CreateTimer();
        ticker.Interval = TimeSpan.FromSeconds(1);
        ticker.Tick += (_, _) =>
        {
            if (this.driver.Status.Running)
                this.ShowRun();
        };
        ticker.Start();
    }


    protected override async void OnAppearing()
    {
        base.OnAppearing();
#if IOS || ANDROID
        // a locked phone suspends the app - its host stops advertising and the runner's agent stops answering mid-run
        DeviceDisplay.Current.KeepScreenOn = true;
#endif
        this.header.Text = "Starting the scenario host…";
        try
        {
            var info = await this.state.GetInfo();
            this.header.Text = $"{info.LocalName} ({info.Platform})";
            this.transports.Text = String.Join("\n", info.Transports.Select(t =>
                $"{(t.HostRunning && t.ClientSupported ? "✅" : "⛔️")} {t.Name}{(t.Problem == null ? "" : " - " + t.Problem)}"));
        }
        catch (Exception ex)
        {
            this.header.Text = "The scenario host didn't start";
            this.transports.Text = ex.ToString();
        }
        this.ShowHost();
        this.ShowRun();
    }


    void ShowHost()
    {
        var clients = this.hostState.Clients;
        var who = clients.Count == 0 ? "no clients connected" : String.Join("\n", clients.Select(x => "• " + x));
        this.host.Text = $"Hosting\n{who}\n\nLast: {this.hostState.LastActivity ?? "nothing yet"}";
    }


    void ShowRun()
    {
        var status = this.driver.Status;
        if (status.RunId == null)
        {
            this.run.Text = "Client: waiting for the runner";
            return;
        }

        var passed = status.Results.Count(x => x.Passed);
        var failed = status.Results.Count - passed;
        var lines = status.Results.TakeLast(12).Select(x => $"{(x.Passed ? "✓" : "✗")} {x.Name}{(x.Passed ? "" : " - " + x.Message)}");
        var elapsed = status.CurrentStarted is { } started ? $" ({DateTimeOffset.UtcNow - started:m\\:ss})" : "";
        this.run.Text = $"Client - {(status.Running ? "running" : "finished")}: {passed} passed, {failed} failed of {status.Total}"
            + (status.Current == null ? "" : $"\nNow: {status.Current}{elapsed}")
            + (status.Step == null ? "" : $"\n      {status.Step}")
            + "\n\n" + String.Join("\n", lines);
    }
}


public class App(MainPage page) : Application
{
    protected override Window CreateWindow(IActivationState? activationState) => new(new NavigationPage(page));
}
