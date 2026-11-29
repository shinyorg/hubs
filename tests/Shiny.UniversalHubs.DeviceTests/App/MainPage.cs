using Microsoft.Maui.Controls.Shapes;

namespace Shiny.UniversalHubs.DeviceTests;

/// <summary>
/// What this device is doing, for whoever is watching it: its host name and transports, and the run in progress. The
/// runner never touches the UI - everything goes through the DevFlow extension.
/// </summary>
public class MainPage : ContentPage
{
    readonly DeviceTestState state;
    readonly ScenarioDriver driver;
    readonly Label header = new() { FontSize = 18, FontAttributes = FontAttributes.Bold };
    readonly Label transports = new() { FontSize = 13 };
    readonly Label run = new() { FontSize = 13 };


    public MainPage(DeviceTestState state, ScenarioDriver driver)
    {
        this.state = state;
        this.driver = driver;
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
                    new Border { StrokeShape = new RoundRectangle { CornerRadius = 8 }, Padding = 12, Content = this.run }
                }
            }
        };
        driver.Changed += () => this.Dispatcher.Dispatch(this.ShowRun);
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
        this.ShowRun();
    }


    void ShowRun()
    {
        var status = this.driver.Status;
        if (status.RunId == null)
        {
            this.run.Text = "Waiting for the runner";
            return;
        }

        var passed = status.Results.Count(x => x.Passed);
        var failed = status.Results.Count - passed;
        var lines = status.Results.TakeLast(12).Select(x => $"{(x.Passed ? "✓" : "✗")} {x.Name}{(x.Passed ? "" : " - " + x.Message)}");
        this.run.Text = $"{(status.Running ? "Running" : "Finished")}: {passed} passed, {failed} failed of {status.Total}"
            + (status.Current == null ? "" : $"\nNow: {status.Current}")
            + "\n\n" + String.Join("\n", lines);
    }
}


public class App(MainPage page) : Application
{
    protected override Window CreateWindow(IActivationState? activationState) => new(new NavigationPage(page));
}
