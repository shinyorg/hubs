using GameSample.Services;

namespace GameSample.Pages;

/// <summary>
/// Draws the field, square and as large as fits
/// </summary>
public sealed class ArenaDrawable(ArenaApp arena) : IDrawable
{
    static readonly Color[] Colors = [Color.FromArgb("#E4572E"), Color.FromArgb("#17BEBB"), Color.FromArgb("#FFC914"), Color.FromArgb("#76B041"), Color.FromArgb("#A846A0"), Color.FromArgb("#4C6EF5"), Color.FromArgb("#F77FBE"), Color.FromArgb("#9C6644")];

    /// <summary>
    /// Where the thumb went down and where it is, null while it is up
    /// </summary>
    public (PointF From, PointF To)? Stick { get; set; }


    public void Draw(ICanvas canvas, RectF area)
    {
        const float Margin = 24;
        var size = Math.Min(area.Width, area.Height) - Margin * 2;
        var (left, top) = ((area.Width - size) / 2, (area.Height - size) / 2);
        canvas.FillColor = Color.FromArgb("#1B1B2F");
        canvas.FillRoundedRectangle(left - Margin / 2, top - Margin / 2, size + Margin, size + Margin, 16);

        if (arena.World is { } world)
        {
            canvas.FillColor = Microsoft.Maui.Graphics.Colors.Gold;
            foreach (var gem in world.Gems)
                canvas.FillRectangle(left + gem.X * size - 5, top + gem.Y * size - 5, 10, 10);

            canvas.FontSize = 12;
            foreach (var player in world.Players)
            {
                var (x, y) = (left + player.X * size, top + player.Y * size);
                canvas.Alpha = player.IsAway ? 0.35f : 1;
                canvas.FillColor = Colors[player.Id % Colors.Length];
                canvas.FillCircle(x, y, 14);
                if (player.Id == arena.PlayerId)
                {
                    canvas.StrokeColor = Microsoft.Maui.Graphics.Colors.White;
                    canvas.StrokeSize = 2;
                    canvas.DrawCircle(x, y, 17);
                }
                canvas.FontColor = Microsoft.Maui.Graphics.Colors.White;
                canvas.DrawString($"{player.Name} {player.Score}", x, y - 22, HorizontalAlignment.Center);
            }
            canvas.Alpha = 1;
        }

        if (this.Stick is { } stick)
        {
            canvas.StrokeColor = Microsoft.Maui.Graphics.Colors.White.WithAlpha(0.4f);
            canvas.StrokeSize = 3;
            canvas.DrawCircle(stick.From, 40);
            canvas.DrawLine(stick.From, stick.To);
        }
    }
}
