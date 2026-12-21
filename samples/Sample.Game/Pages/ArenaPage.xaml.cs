using GameSample.Services;

namespace GameSample.Pages;

public partial class ArenaPage : ContentPage
{
    // how far to drag for full speed
    const float FullSpeed = 40;

    ArenaDrawable? drawable;
    IDispatcherTimer? frames;
    int frame;

    public ArenaPage() => this.InitializeComponent();

    ArenaViewModel? Model => this.BindingContext as ArenaViewModel;


    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();
        if (this.Model is { } model)
            this.Field.Drawable = this.drawable = new ArenaDrawable(model.Arena);
    }


    protected override void OnAppearing()
    {
        base.OnAppearing();
        this.frames = this.Dispatcher.CreateTimer();
        this.frames.Interval = TimeSpan.FromMilliseconds(16);
        this.frames.Tick += this.OnFrame;
        this.frames.Start();
    }


    protected override void OnDisappearing()
    {
        this.frames?.Stop();
        base.OnDisappearing();
    }


    // the host's world comes 30 times a second, and is drawn at 60
    void OnFrame(object? sender, EventArgs e)
    {
        if (this.Model is not { IsPlaying: true } model)
            return;

        model.Arena.Steer(this.Direction());
        this.Field.Invalidate();
        if (++this.frame % 15 == 0)
            model.ShowLink();
    }


    Steering Direction()
        => this.drawable?.Stick is { } stick ? new Steering((stick.To.X - stick.From.X) / FullSpeed, (stick.To.Y - stick.From.Y) / FullSpeed) : default;


    void OnTouched(object? sender, TouchEventArgs e)
    {
        if (this.drawable != null && e.Touches.Length > 0)
            this.drawable.Stick = (this.drawable.Stick?.From ?? e.Touches[0], e.Touches[0]);
    }

    void OnReleased(object? sender, TouchEventArgs e) => this.LetGo();
    void OnCancelled(object? sender, EventArgs e) => this.LetGo();

    void LetGo()
    {
        if (this.drawable != null)
            this.drawable.Stick = null;
    }
}
